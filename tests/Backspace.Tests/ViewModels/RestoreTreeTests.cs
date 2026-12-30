using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Backspace.Services;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.ViewModels;

/// <summary>
/// U405: Restore's tree keeps what is ticked as the few choices made, and
/// turns them into the fewest paths to restore: a ticked folder is one path
/// however many files it holds; a file left out of it names the folder's
/// other items instead. Nothing not ticked is ever restored.
/// </summary>
public class RestoreTreeTests
{
    private static readonly Dictionary<string, string[]> Folders = new()
    {
        [""] = ["Documents", "Photos", "notes.txt"],
        ["Documents"] = ["Documents/Letters", "Documents/budget.csv", "Documents/plan.docx"],
        ["Documents/Letters"] = ["Documents/Letters/a.pdf", "Documents/Letters/b.pdf"],
        ["Photos"] = ["Photos/cat.jpg"],
    };
    private static IReadOnlyList<string>? ChildrenOf(string folder) => Folders.GetValueOrDefault(folder);

    [Fact]
    public void NothingIsTickedAtFirst()
    {
        var ticks = new TreeTicks();
        Assert.True(ticks.IsEmpty);
        Assert.False(ticks.Effective("Documents/plan.docx"));
        Assert.Equal(Array.Empty<string>(), ticks.Paths(ChildrenOf));
    }

    [Fact]
    public void ATickedFolderIsOnePath_AndHoldsEverythingInIt()
    {
        var ticks = new TreeTicks();
        ticks.Set("Documents", true);
        Assert.Equal(new[] { "Documents" }, ticks.Paths(ChildrenOf));
        Assert.True(ticks.Effective("Documents/Letters/a.pdf"));
        Assert.False(ticks.Effective("Photos/cat.jpg"));
        Assert.True(ticks.Display("Documents", isFolder: true));
        Assert.Null(ticks.Display("", isFolder: true));   // the source: some of it
    }

    [Fact]
    public void AFileLeftOutOfATickedFolder_NamesTheFolderItsOtherItems()
    {
        var ticks = new TreeTicks();
        ticks.Set("Documents", true);
        ticks.Set("Documents/Letters/a.pdf", false);
        Assert.Null(ticks.Display("Documents", isFolder: true));
        Assert.Null(ticks.Display("Documents/Letters", isFolder: true));
        Assert.False(ticks.Effective("Documents/Letters/a.pdf"));
        Assert.Equal(new[] { "Documents/Letters/b.pdf", "Documents/budget.csv", "Documents/plan.docx" }, ticks.Paths(ChildrenOf));
        // Without the folder's items listed, it can't say yet.
        Assert.Null(ticks.Paths(_ => null));
    }

    [Fact]
    public void TickingAgain_ForgetsWhatWasChosenInside()
    {
        var ticks = new TreeTicks();
        ticks.Set("Documents", true);
        ticks.Set("Documents/Letters/a.pdf", false);
        ticks.Set("Documents/Letters", true);
        Assert.Equal(1, ticks.Count);   // only Documents: Letters follows it
        Assert.True(ticks.Display("Documents", isFolder: true));
        ticks.Set("Documents", false);
        Assert.True(ticks.IsEmpty);
        Assert.Equal(0, ticks.Count);
    }

    [Fact]
    public void FilesTickedInUntickedFolders_AreEachNamed_WithoutListingTheirFolders()
    {
        var ticks = new TreeTicks();
        ticks.SetMany(new[] { "Documents/Letters/b.pdf", "Photos/cat.jpg" }, true);
        Assert.Equal(new[] { "Documents/Letters/b.pdf", "Photos/cat.jpg" }, ticks.Paths(_ => null));
        Assert.Null(ticks.Display("Documents", isFolder: true));
        Assert.False(ticks.Display("Documents/plan.docx", isFolder: false));
    }

    [Fact]
    public void EverythingTicked_IsTheWholeSource()
    {
        var ticks = new TreeTicks();
        ticks.Set("", true);
        Assert.Equal(new[] { "" }, ticks.Paths(ChildrenOf));
        ticks.Set("notes.txt", false);
        Assert.Equal(new[] { "Documents", "Photos" }, ticks.Paths(ChildrenOf));
    }

    [Fact]
    public void ANameSharingAFoldersStart_IsNotInsideIt()
    {
        var ticks = new TreeTicks();
        ticks.Set("Doc", true);
        ticks.Set("Doc s", true);
        ticks.Set("Doc/x", false);
        Assert.False(ticks.Effective("Docs/x"));
        Assert.True(ticks.Effective("Doc s/y"));
        Assert.False(ticks.Effective("Doc/x"));
        Assert.True(ticks.Effective("Doc/y"));
        Assert.True(ticks.Display("Doc s", isFolder: true));
        Assert.Null(ticks.Display("Doc", isFolder: true));
    }

    [Fact]
    public void TheIndex_SaysWhatEachFolderHolds()
    {
        var index = RevisionIndex.Build(new[]
        {
            new RevisionTreeNode("", true, 0, DateTime.UtcNow),
            new RevisionTreeNode("Documents/Letters/a.pdf", false, 10, DateTime.UtcNow), // before its folders
            new RevisionTreeNode("Documents", true, 0, DateTime.UtcNow),
            new RevisionTreeNode("Documents/Letters", true, 0, DateTime.UtcNow),
            new RevisionTreeNode("Documents/plan.docx", false, 5, DateTime.UtcNow),
            new RevisionTreeNode("Photos/cat.jpg", false, 7, DateTime.UtcNow),             // its folder never listed
        });
        Assert.Equal((3, 22L), index.FolderSize(""));
        Assert.Equal((2, 15L), index.FolderSize("Documents"));
        Assert.Equal((1, 7L), index.FolderSize("Photos"));
        Assert.Equal(new[] { "Documents", "Photos" }, index.ChildrenOf("").Select(n => n.Path).OrderBy(p => p));
        Assert.True(index.Contains("Photos"));
        Assert.False(index.Contains("Photo"));
        Assert.Equal(3, index.Files);
    }

    [Theory]
    [InlineData("photos 2024", "Photos/2024", true)]
    [InlineData("photos 2024", "Photos/2024/cat.jpg", false)] // shown inside the folder found
    [InlineData("photos 2024", "Photos/2023/cat 2024.jpg", true)]
    [InlineData("photos 2024", "Photos/2023/cat.jpg", false)]
    [InlineData("tax", "Tax/2023.pdf", false)]
    [InlineData("tax", "Documents/tax notes.txt", true)]
    [InlineData("*.PDF", "Documents/Letters/a.pdf", true)]
    [InlineData("*.pdf", "Documents/pdf/notes.txt", false)]
    [InlineData("a?.pdf", "Documents/ab.pdf", true)]
    [InlineData("Letters/*.pdf", "Documents/Letters/a.pdf", false)]
    [InlineData("*/Letters/*.pdf", "Documents/Letters/a.pdf", true)]
    public void TheSearch_FindsEveryWord_AndNamesByPattern(string query, string path, bool found) =>
        Assert.Equal(found, RestoreTree.Matcher(query)(path));

    /// <summary>A backslash is part of a name on macOS and Linux (U438).</summary>
    [Fact]
    public void TheSearch_TakesTheSystemsOwnSeparator() =>
        Assert.True(RestoreTree.Matcher("letters" + System.IO.Path.DirectorySeparatorChar + "a")("Documents/Letters/a.pdf"));

    [AvaloniaFact]
    public async Task ATreeShowsWhatTheRevisionLacks_InItsFolder_AndRestoresItFromEarlier()
    {
        var reading = new RevisionReading("k", new[]
        {
            new RevisionTreeNode("Finance", true, 0, DateTime.UtcNow),
            new RevisionTreeNode("Finance/report.docx", false, 4, DateTime.UtcNow),
            new RevisionTreeNode("letter.txt", false, 3, DateTime.UtcNow),
        });
        using var tree = new RestoreTree(40, reading, new[] { "/Finance/accounts.xlsx", "/Finance/report.docx", "/Gone/old.pst" },
            (_, _) => throw new InvalidOperationException("read whole: nothing listed on its own"));
        Assert.True(await tree.StartAsync());
        // report.docx is in the revision (saved in part): not lacking.
        Assert.Equal(new[] { "Finance/accounts.xlsx", "Gone/old.pst" }, tree.NotSaved);
        // At the top: Finance, then old.pst where Gone would be, then letter.txt.
        Assert.Equal(new[] { "Finance", "Gone/old.pst", "letter.txt" }, tree.Rows.Select(r => r.Path));
        Assert.True(tree.Rows[1].IsMissing);
        Assert.Equal(Shown("Gone/old.pst"), tree.Rows[1].Name);

        tree.Rows.Single(r => r.Path == "Finance").IsChecked = true;
        var choice = await tree.ChooseAsync();
        Assert.Equal(new[] { "Finance" }, choice!.Paths);
        Assert.Equal(new[] { "/Finance/accounts.xlsx" }, choice.BringBack);
        Assert.Equal((1, 4L), (choice.Files, choice.Bytes));

        tree.AllNotSavedTicked = true;
        choice = await tree.ChooseAsync();
        Assert.Equal(new[] { "Finance" }, choice!.Paths);
        Assert.Equal(new[] { "/Finance/accounts.xlsx", "/Gone/old.pst" }, choice.BringBack);
        Assert.EndsWith("(2 from earlier revisions)", tree.SelectionLabel);
    }

    /// <summary>U463: a search made while the revision is still being read also
    /// finds what the revision lacks once that is known, and a folder clicked
    /// again while it loads lists its items once.</summary>
    [AvaloniaFact]
    public async Task What_is_asked_while_the_revision_is_read_is_complete_once_it_is()
    {
        var now = DateTime.UtcNow;
        var end = new TaskCompletionSource<IReadOnlyList<RevisionTreeNode>>();
        var folder = new TaskCompletionSource<IReadOnlyList<RevisionDirEntry>>();
        var reading = new RevisionReading("k", 2, (_, _) => end.Task);
        using var tree = new RestoreTree(40, reading, new[] { "/Finance/accounts.xlsx", "/Finance/other.txt" },
            async (path, _) => path.Length == 0 ? [new RevisionDirEntry("Finance", true, 0, now)] : await folder.Task);
        Assert.True(await tree.StartAsync());
        var row = Assert.Single(tree.Rows);
        var clicks = new[] { tree.ToggleAsync(row), tree.ToggleAsync(row), tree.ToggleAsync(row) };
        folder.SetResult([new RevisionDirEntry("a.txt", false, 1, now), new RevisionDirEntry("b.txt", false, 1, now)]);
        await Task.WhenAll(clicks);
        Assert.Equal(new[] { "Finance", "Finance/accounts.xlsx", "Finance/other.txt", "Finance/a.txt", "Finance/b.txt" }, tree.Rows.Select(r => r.Path));

        tree.SearchText = "accounts";
        await tree.SearchNowAsync();
        Assert.Empty(tree.Hits);
        end.SetResult([new("Finance", true, 0, now), new("Finance/a.txt", false, 1, now), new("Finance/b.txt", false, 1, now)]);
        await reading.Whole;
        for (var i = 0; i < 100 && tree.Hits.Count == 0; i++) await Task.Delay(20);
        Assert.Equal(new[] { "Finance/accounts.xlsx" }, tree.Hits.Select(h => h.Path));
        Assert.Equal(new[] { "Finance", "Finance/accounts.xlsx" }, tree.Found.Select(r => r.Path));
        // Searching goes on as before.
        tree.SearchText = "a.txt";
        await tree.SearchNowAsync();
        Assert.Equal(new[] { "Finance/a.txt" }, tree.Hits.Select(h => h.Path));
    }

    /// <summary>A search shows a tree: what it found, in the folders it is in,
    /// open, so where it is shows and its folder can be ticked whole (owner,
    /// 16 December 2026: "show the tree but filtered to only show nodes that match").</summary>
    [AvaloniaFact]
    public async Task TheSearch_ShowsWhatItFound_InItsFolders_AndAFolderCanBeTickedWhole()
    {
        var now = DateTime.UtcNow;
        var reading = new RevisionReading("k", new[]
        {
            new RevisionTreeNode("Documents", true, 0, now),
            new RevisionTreeNode("Documents/Letters", true, 0, now),
            new RevisionTreeNode("Documents/Letters/2024 tax.pdf", false, 5, now),
            new RevisionTreeNode("Documents/Letters/hello.txt", false, 3, now),
            new RevisionTreeNode("Documents/tax notes.txt", false, 2, now),
            new RevisionTreeNode("Documents/other.txt", false, 1, now),
            new RevisionTreeNode("Tax", true, 0, now),
            new RevisionTreeNode("Tax/2023.pdf", false, 7, now),
            new RevisionTreeNode("Tax/Old", true, 0, now),
            new RevisionTreeNode("Tax/Old/a.pdf", false, 9, now),
            new RevisionTreeNode("Music", true, 0, now),
            new RevisionTreeNode("Music/song.mp3", false, 4, now),
        });
        using var tree = new RestoreTree(3, reading, Array.Empty<string>(),
            (_, _) => throw new InvalidOperationException("read whole: nothing listed on its own"));
        Assert.True(await tree.StartAsync());
        tree.SearchText = "tax";
        await tree.SearchNowAsync();

        // What was found: the Tax folder and two files elsewhere.
        Assert.Equal(new[] { "Documents/Letters/2024 tax.pdf", "Documents/tax notes.txt", "Tax" },
            tree.Hits.Select(h => h.Path).Order(StringComparer.Ordinal));
        // Shown in their folders, open; the Tax folder found shows closed, all it holds inside.
        Assert.Equal(new[]
        {
            "0 Documents", "1 Documents/Letters", "2 Documents/Letters/2024 tax.pdf", "1 Documents/tax notes.txt", "0 Tax",
        }, tree.Found.Select(r => $"{r.Depth} {r.Path}"));
        Assert.Equal(new[] { false, false, true, true, true }, tree.Found.Select(r => r.IsHit));
        Assert.True(tree.Found[0].IsExpanded);
        Assert.False(tree.Found[4].IsExpanded);
        Assert.DoesNotContain(tree.Found, r => r.Path.StartsWith("Music", StringComparison.Ordinal));

        // The found folder opens on everything in it.
        await tree.ToggleAsync(tree.Found[4]);
        Assert.Equal(new[] { "Tax/Old", "Tax/2023.pdf" }, tree.Found.Skip(5).Select(r => r.Path));
        // A folder holding what was found closes and opens again.
        await tree.ToggleAsync(tree.Found[0]);
        Assert.Equal(new[] { "Documents", "Tax", "Tax/Old", "Tax/2023.pdf" }, tree.Found.Select(r => r.Path));
        await tree.ToggleAsync(tree.Found[0]);
        Assert.Equal(7, tree.Found.Count);

        // The folder of a result ticked: everything in it, not only what was found.
        tree.Found.Single(r => r.Path == "Documents/Letters").IsChecked = true;
        var choice = await tree.ChooseAsync();
        Assert.Equal(new[] { "Documents/Letters" }, choice!.Paths);
        Assert.Equal((2, 8L), (choice.Files, choice.Bytes));
        // Tick all found: only what was found.
        tree.UntickAll();
        tree.AllHitsTicked = true;
        choice = await tree.ChooseAsync();
        Assert.Equal(new[] { "Documents/Letters/2024 tax.pdf", "Documents/tax notes.txt", "Tax" }, choice!.Paths.Order(StringComparer.Ordinal));
        Assert.True(tree.Found.Single(r => r.Path == "Documents").IsChecked is null);
    }

    [Fact]
    public void ManyPaths_OnlyThoseChosenLeave()
    {
        // A folder of 5,000 files with one left out: 4,999 paths chosen.
        var chosen = Enumerable.Range(0, 5000).Where(i => i != 17).Select(i => $"Big/file-{i:D4}.txt")
            .Append("Docs/a.txt").Append("Docs/Deep/b.txt").ToList();
        var keep = ResticEngine.Chooser(chosen);
        Assert.True(keep("Big/file-0016.txt"));
        Assert.False(keep("Big/file-0017.txt")); // left out: restored to staging, never published
        Assert.False(keep("Big"));
        Assert.True(keep("Docs/a.txt"));
        Assert.False(keep("Docs/c.txt"));
        Assert.False(keep("Docs/Deep"));
        Assert.True(ResticEngine.Chooser(new[] { "Docs/" })("Docs/Deep/b.txt"));
        Assert.False(ResticEngine.Chooser(new[] { "Docs" })("Docsx/a.txt"));
        Assert.True(ResticEngine.Chooser(new[] { "" })("anything/at/all"));
    }

    private static string Shown(string path) => path.Replace('/', System.IO.Path.DirectorySeparatorChar);
}
