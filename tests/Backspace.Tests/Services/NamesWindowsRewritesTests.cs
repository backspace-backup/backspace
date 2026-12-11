using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// U369: names Windows' ordinary path handling changes (a file named "nul"
/// becomes its null device, "notes." becomes "notes", a folder named "..." is
/// read as the folder holding it). Backspace's own walks over a source, a
/// restore's staging and its cleanup read each entry by its name as written:
/// before, a folder named "..." made the size walk run until its deadline and
/// the cleanup recurse until the process ran out of stack.
/// </summary>
public class NamesWindowsRewritesTests
{
    private static readonly string[] Files =
    {
        "nul", "notes", "notes.", "draft ", "CON", "aux.txt", "plain.txt",
        ".../inside.txt", ".../.../deeper.txt", "folder./a.txt",
    };

    private static string Literal(string path) => ResticEngine.ToLiteral(path);

    private static string MakeTree(string root)
    {
        var tree = Path.Combine(root, "tree");
        foreach (var relative in Files)
        {
            var path = Literal(Path.Combine(tree, relative.Replace('/', Path.DirectorySeparatorChar)));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "contents of " + relative);
        }
        return tree;
    }

    private static void Remove(string tree)
    {
        // Every name as written, on every system (SafeTreeDelete is Windows-only code).
        Backspace.Tests.Scenarios.ScenarioContext.DeleteWithoutFollowingLinks(tree);
        Assert.False(Directory.Exists(tree), "The test tree must be removed: " + tree);
    }

    [Fact]
    public void Listing_reads_every_name_as_written()
    {
        using var ws = new TempWorkspace("names-list");
        var tree = MakeTree(ws.Root);
        try
        {
            var top = ResticEngine.LiteralEntries(tree).ToList();
            var names = top.Select(e => Path.GetFileName(ResticEngine.WithoutLiteralPrefix(e.Path))).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            Assert.Equal(new[] { "...", "CON", "aux.txt", "draft ", "folder.", "notes", "notes.", "nul", "plain.txt" }, names);
            foreach (var (path, attributes) in top)
            {
                var name = Path.GetFileName(ResticEngine.WithoutLiteralPrefix(path));
                var relative = ResticEngine.RelativeLiteral(tree, path);
                Assert.Equal(name, relative);
                if (name is "..." or "folder.") { Assert.True((attributes & FileAttributes.Directory) != 0, name); continue; }
                // Each is the file itself: its own contents, not a device or a neighbour.
                Assert.True((attributes & FileAttributes.Directory) == 0, name);
                Assert.Equal("contents of " + name, File.ReadAllText(path));
                Assert.Equal(("contents of " + name).Length, new FileInfo(path).Length);
            }
            // Only the names Windows would change carry the prefix there.
            if (OperatingSystem.IsWindows())
                Assert.Equal(new[] { "...", "CON", "aux.txt", "draft ", "folder.", "notes.", "nul" },
                    top.Where(e => e.Path.StartsWith(@"\\?\", StringComparison.Ordinal))
                       .Select(e => Path.GetFileName(ResticEngine.WithoutLiteralPrefix(e.Path))).OrderBy(n => n, StringComparer.Ordinal));
        }
        finally { Remove(tree); }
        Assert.False(Directory.Exists(tree));
    }

    [Fact]
    public void A_walk_into_a_folder_named_dots_ends_and_counts_each_file_once()
    {
        using var ws = new TempWorkspace("names-walk");
        var tree = MakeTree(ws.Root);
        try
        {
            var seen = new ConcurrentBag<string>();
            var finished = TreeWalk.Walk(tree, (entry, _) =>
            {
                if (!entry.IsDirectory) seen.Add(ResticEngine.RelativeLiteral(tree, entry.FullPath));
                return false;
            }, DateTime.UtcNow.AddSeconds(30), CancellationToken.None);
            Assert.True(finished, "the walk reached its deadline");
            Assert.Equal(Files.OrderBy(f => f, StringComparer.Ordinal), seen.OrderBy(f => f, StringComparer.Ordinal));
            // FullPath keeps the names without the prefix, for filters.
            Assert.All(TreeWalk.List(tree), e => Assert.False(e.FullPath.StartsWith(@"\\?\", StringComparison.Ordinal)));
            Assert.Equal(Files.Length, FolderExclusion.Measure(tree, TimeSpan.FromSeconds(30), CancellationToken.None)!.Value.Files);
        }
        finally { Remove(tree); }
    }

    [Fact]
    public void A_name_is_joined_and_made_relative_as_written()
    {
        var root = OperatingSystem.IsWindows() ? @"C:\restore" : "/restore";
        var sep = Path.DirectorySeparatorChar;
        // Nothing Windows would change: the ordinary full path, as before.
        Assert.Equal($"{root}{sep}a{sep}b.txt", ResticEngine.JoinLiteral(root, "a/b.txt"));
        var dots = ResticEngine.JoinLiteral(root, ".../x");
        Assert.Equal($"{root}{sep}...{sep}x", ResticEngine.WithoutLiteralPrefix(dots));
        Assert.Equal(OperatingSystem.IsWindows(), dots.StartsWith(@"\\?\", StringComparison.Ordinal));
        Assert.Equal(".../x", ResticEngine.RelativeLiteral(root, dots));
        Assert.Equal("notes.", ResticEngine.RelativeLiteral(root, ResticEngine.JoinLiteral(root, "notes.")));
        Assert.Equal(".", ResticEngine.RelativeLiteral(root, root + sep));
        Assert.Throws<InvalidOperationException>(() => ResticEngine.RelativeLiteral(root, root + "2" + sep + "x"));
        // ToLiteral leaves a relative path, a device path and a \\?\ path alone.
        Assert.Equal("a.", ResticEngine.ToLiteral("a."));
        Assert.Equal(@"\\.\nul", ResticEngine.ToLiteral(@"\\.\nul"));
        Assert.Equal(@"\\?\C:\x.", ResticEngine.ToLiteral(@"\\?\C:\x."));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(@"\\?\C:\x.", ResticEngine.ToLiteral(@"C:\x."));
            Assert.Equal(@"\\?\UNC\server\share\x.", ResticEngine.ToLiteral(@"\\server\share\x."));
        }
    }
}
