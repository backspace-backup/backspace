using System;
using System.IO;
using System.Text;
using System.Threading;
using Backspace.Services;
using Backspace.Services.Fuse;
using Backspace.Services.WebDav;
using Backspace.Tests.Scenarios;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U463 (code review, 29 December 2026): Finder asks for "été" with its
/// accents apart from the letters; the backup holds it as Windows writes it.</summary>
[Collection(ScenarioCollection.Name)]
public sealed class AccentedNamesTests
{
    private static string Apart(string name) => name.Normalize(NormalizationForm.FormD);
    private static readonly DateTime When = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    private static void AsOnMacOS(bool mac, Action test)
    {
        var before = AccentedNames.Joined;
        AccentedNames.Joined = mac;
        try { test(); } finally { AccentedNames.Joined = before; }
    }

    [Fact]
    public void A_snapshots_file_is_found_however_its_accents_are_written()
    {
        SnapshotTree Tree() => SnapshotTree.Build([
            new RevisionTreeNode("", true, 0, When), new RevisionTreeNode("Été", true, 0, When),
            new RevisionTreeNode("Été/plage dorée.jpg", false, 20, When), new RevisionTreeNode("Été/" + Apart("café") + ".txt", false, 30, When),
            new RevisionTreeNode("Été/café.txt", false, 40, When)]);
        AsOnMacOS(true, () =>
        {
            var tree = Tree();
            Assert.Equal("Été/plage dorée.jpg", tree.Find(Apart("Été/plage dorée.jpg"))?.Path);
            Assert.Equal("Été/plage dorée.jpg", tree.Find(Apart("été/PLAGE DORÉE.jpg"))?.Path);
            // Both ways in one folder (a snapshot from Linux): each as itself.
            Assert.Equal(40, tree.Find("Été/café.txt")!.SizeBytes);
            Assert.Equal(30, tree.Find("Été/" + Apart("café") + ".txt")!.SizeBytes);
            Assert.Null(tree.Find(Apart("Été/plage doree.jpg")));
            Assert.Null(tree.Find("Été/plage doree.jpg"));
        });
        // Windows and Linux take them for two names.
        AsOnMacOS(false, () => Assert.Null(Tree().Find(Apart("Été/plage dorée.jpg"))));
    }

    [Fact]
    public void A_path_is_taken_as_its_folders_list_it()
    {
        using var workspace = new TempWorkspace("accents");
        var folder = Directory.CreateDirectory(Path.Combine(workspace.Root, "Été")).FullName;
        var file = Path.Combine(folder, "plage dorée.jpg");
        File.WriteAllText(file, "x");
        AsOnMacOS(true, () =>
        {
            Assert.Equal(file, AccentedNames.AsListed(Path.Combine(workspace.Root, Apart("Été"), Apart("plage dorée.jpg"))));
            Assert.Equal(file, AccentedNames.AsListed(file));
            var missing = Path.Combine(folder, "là.txt");
            Assert.Equal(missing, AccentedNames.AsListed(missing));
            Assert.Equal("relative é", AccentedNames.AsListed("relative é"));
        });
    }
}
