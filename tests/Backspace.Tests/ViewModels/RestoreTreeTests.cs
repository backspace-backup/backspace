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
    [InlineData("photos 2024", "Photos/2024/cat.jpg", true)]
    [InlineData("photos 2024", "Photos/2023/cat.jpg", false)]
    [InlineData("*.PDF", "Documents/Letters/a.pdf", true)]
    [InlineData("*.pdf", "Documents/pdf/notes.txt", false)]
    [InlineData("a?.pdf", "Documents/ab.pdf", true)]
    [InlineData("Letters/*.pdf", "Documents/Letters/a.pdf", false)]
    [InlineData("*/Letters/*.pdf", "Documents/Letters/a.pdf", true)]
    [InlineData("letters\\a", "Documents/Letters/a.pdf", true)]
    public void TheSearch_FindsEveryWord_AndNamesByPattern(string query, string path, bool found) =>
        Assert.Equal(found, RestoreTree.Matcher(query)(path));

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

    [Fact]
    public void ManyPaths_AskResticForTheirFolders_AndOnlyThoseChosenLeave()
    {
        // A folder of 5,000 files with one left out: 4,999 paths chosen.
        var chosen = Enumerable.Range(0, 5000).Where(i => i != 17).Select(i => $"Big/file-{i:D4}.txt")
            .Append("Docs/a.txt").Append("Docs/Deep/b.txt").ToList();
        var asked = ResticEngine.CoarseIncludes(chosen);
        Assert.Equal(new[] { "Big", "Docs/Deep/b.txt", "Docs/a.txt" }, asked);
        // Few stay as they are; one already inside another is dropped.
        Assert.Equal(new[] { "Docs" }, ResticEngine.CoarseIncludes(new[] { "Docs", "Docs/a.txt" }));
        Assert.Equal(new[] { "" }, ResticEngine.CoarseIncludes(new[] { "", "Docs" }));
        // Too many at the top: the whole source.
        Assert.Equal(new[] { "" }, ResticEngine.CoarseIncludes(Enumerable.Range(0, 1001).Select(i => $"f{i}").ToList()));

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
