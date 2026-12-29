using System;
using System.IO;
using System.Text;
using System.Threading;
using Avalonia.Headless.XUnit;
using Backspace.Models;
using Backspace.Services;
using Backspace.Services.Fuse;
using Backspace.Services.WebDav;
using Backspace.Tests.Scenarios;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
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

    /// <summary>A rule with an accent among the letters of <c>[…]</c> taken apart
    /// would also match the plain letter; a comment stays one line.</summary>
    [Fact]
    public void Rules_are_followed_by_their_other_ways_of_writing_only_where_that_is_safe()
    {
        const string rules = "# été\n*.tmp\r\nété/\n[eé]*.log\n!à/b\n";
        AsOnMacOS(true, () =>
        {
            Assert.Equal("# été\n*.tmp\r\nété/\n" + Apart("été/") + "\n[eé]*.log\n!à/b\n" + Apart("!à/b") + "\n", AccentedNames.InRules(rules));
            Assert.Equal(["été/"], AccentedNames.OtherWays(Apart("été/")));
            Assert.Equal(4, FilterTranslator.CompileRules(rules).Count);
            Assert.Same("*.tmp", AccentedNames.InRules("*.tmp"));
        });
        AsOnMacOS(false, () => Assert.Same(rules, AccentedNames.InRules(rules)));
    }

    /// <summary>Unticked in the folder list, then added by its path with its
    /// accents written otherwise: its own backup must hold its files.</summary>
    [Fact]
    public void An_unticked_folder_added_as_a_source_is_not_left_out_however_it_is_written()
    {
        var folder = OperatingSystem.IsWindows() ? @"C:\Photos\Été" : "/Photos/Été";
        var filters = PickerExclusions.With("*.tmp\n", [Apart(folder)]);
        bool LeftOut(string source) => FilterTranslator.Evaluate(FilterTranslator.CompileRules(PickerExclusions.For(filters, source)), FilterTranslator.ResticPath(Path.Combine(source, "a.jpg"))).Excluded;
        AsOnMacOS(true, () =>
        {
            Assert.False(LeftOut(folder));
            Assert.False(LeftOut(Apart(folder)));
            Assert.False(LeftOut(Path.Combine(folder, "2024")));
            var parent = Path.GetDirectoryName(folder)!;
            Assert.True(FilterTranslator.Evaluate(FilterTranslator.CompileRules(PickerExclusions.For(filters, parent)), FilterTranslator.ResticPath(Path.Combine(folder, "a.jpg"))).Excluded);
        });
    }

    /// <summary>The source saved one way, its folder on the disk named the other,
    /// and the right-click giving either.</summary>
    [AvaloniaTheory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void Older_versions_finds_the_backup_however_the_source_and_the_item_are_written(bool sourceApart, bool askedApart)
    {
        if (!ServiceLocator.Initialized) ServiceLocator.InitializeCore();
        using var workspace = new TempWorkspace("accents-source");
        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(workspace.Root, "Été", "à lire")).FullName, "a.txt");
        File.WriteAllText(file, "x");
        var source = Path.Combine(workspace.Root, sourceApart ? Apart("Été") : "Été");
        ServiceLocator.Config.Update(cfg =>
        {
            cfg.Backups.Clear();
            cfg.Backups.Add(new Backup { Id = "accents", Name = "Accents", SourcePaths = { source } });
        });
        try
        {
            AsOnMacOS(true, () =>
            {
                using var vm = new RestoreViewModel();
                vm.HandleShellLaunchPath(askedApart ? Apart(file) : file);
                Assert.Equal(source, vm.ItemVersions!.SourcePath);
                Assert.Equal("à lire/a.txt", vm.ItemVersions.RelativePath);
                vm.HandleShellLaunchPath(source);
                Assert.Equal("", vm.ItemVersions!.RelativePath);
                vm.HandleShellLaunchPath(Path.Combine(workspace.Root, "Ete", "a.txt"));
                Assert.Null(vm.ItemVersions);
            });
        }
        finally { ServiceLocator.Config.Update(cfg => cfg.Backups.Clear()); }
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
