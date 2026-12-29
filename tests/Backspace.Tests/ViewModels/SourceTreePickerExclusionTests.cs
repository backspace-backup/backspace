using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.ViewModels;

/// <summary>
/// U302 (owner, 4 December 2026): "if I tick C, then untick some folders,
/// and in the future I create a new subfolder in C, it won't be backed up!
/// Very bad. Only if the user does not tick C first but ticks subfolders
/// only, they should be considered as individual sources."
///
/// A ticked folder is one source; each folder unticked inside it is one
/// exclusion rule; folders ticked on their own are separate sources. These
/// tests drive the picker's view model over real folders (the lazy tree
/// loads them as in the app), turn its answer into the backup's Filters text
/// and check what that text leaves out with Backspace's model of restic's
/// matching, and, in the last test, with restic itself.
/// </summary>
public class SourceTreePickerExclusionTests
{
    private readonly ITestOutputHelper _out;
    public SourceTreePickerExclusionTests(ITestOutputHelper output) => _out = output;

    private static (List<string> Sources, List<string> Excluded) Confirm(SourceTreePickerViewModel vm)
    {
        vm.ConfirmCommand.Execute(null);
        Assert.Null(vm.Error);
        Assert.NotNull(vm.Result);
        return (vm.Result!, vm.Exclusions);
    }

    private static FileSystemNode Root(SourceTreePickerViewModel vm, string path)
    {
        vm.Roots.Clear();
        var node = vm.CreateRoot(path, "root");
        vm.Roots.Add(node);
        return node;
    }

    private static FileSystemNode Child(FileSystemNode parent, string name)
    {
        parent.IsExpanded = true;
        return parent.Children.Single(c => string.Equals(Path.GetFileName(c.Path), name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Whether the backup made of these sources and this Filters text
    /// keeps <paramref name="path"/>, as restic matches (E57 checks the model).</summary>
    private static bool BackedUp(List<string> sources, string filters, string path)
        => sources.Any(s => path.StartsWith(s.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || string.Equals(path, s, StringComparison.OrdinalIgnoreCase))
           && !FilterTranslator.Evaluate(FilterTranslator.CompileRules(filters), FilterTranslator.ResticPath(path)).Excluded;

    private static string Fixture(TempWorkspace ws, params string[] folders)
    {
        var top = Path.Combine(ws.Root, "Drive");
        foreach (var f in folders) Directory.CreateDirectory(Path.Combine(top, f));
        return top;
    }

    /// <summary>U463: on macOS and Linux a disk mounted at /home is a top entry
    /// of its own and also inside "/". OK without a change dropped the folders
    /// left out there and made sources nobody ticked. The two entries show the
    /// same box, and a change under either counts.</summary>
    [Fact]
    public void ADiskMountedInsideASource_KeepsTheChoicesMadeThere()
    {
        using var ws = new TempWorkspace("u463-mounted-inside");
        var top = Fixture(ws, Path.Combine("home", "me", "Videos"), Path.Combine("home", "me", "Music"), Path.Combine("home", "you"), "srv");
        var home = Path.Combine(top, "home");
        var videos = Path.Combine(home, "me", "Videos");
        (SourceTreePickerViewModel Vm, FileSystemNode Top, FileSystemNode Home) Open(string[] sources, string[] left, bool homeFirst = false)
        {
            var vm = new SourceTreePickerViewModel(sources, left);
            vm.Roots.Clear();
            var (a, b) = (vm.CreateRoot(top, "/"), vm.CreateRoot(home, "/home"));
            foreach (var r in homeFirst ? new[] { b, a } : new[] { a, b }) vm.Roots.Add(r);
            return (vm, a, b);
        }
        void Is(SourceTreePickerViewModel vm, string[] sources, string[] left)
        {
            var (s, x) = Confirm(vm);
            Assert.Equal(sources, s);
            Assert.Equal(left, x);
        }
        foreach (var homeFirst in new[] { false, true })
        {
            // Nothing changed, opened as far as the folder left out or not at all.
            var (vm, _, h) = Open([top], [videos], homeFirst);
            Is(vm, [top], [videos]);
            Assert.False(Child(Child(h, "me"), "Videos").IsChecked);
            Is(vm, [top], [videos]);
            (vm, _, _) = Open([top], [], homeFirst);
            Is(vm, [top], []);
            // Unticked under /home, or under /: left out, and shown so in both.
            (vm, var t, h) = Open([top], [], homeFirst);
            Child(t, "srv");
            h.IsChecked = false;
            Assert.False(Child(t, "home").IsChecked);
            Is(vm, [top], [home]);
            (vm, t, h) = Open([top], [], homeFirst);
            Child(Child(Child(t, "home"), "me"), "Videos").IsChecked = false;
            Assert.Null(h.IsChecked);
            Is(vm, [top], [videos]);
            // Both ways one after the other.
            Child(Child(h, "me"), "Music").IsChecked = false;
            Assert.False(Child(Child(Child(t, "home"), "me"), "Music").IsChecked);
            vm.ConfirmCommand.Execute(null);
            Assert.Equal([top], vm.Result!);
            Assert.Equal(new[] { Path.Combine(home, "me", "Music"), videos }, vm.Exclusions.Order());
            // / unticked: /home shows unticked and goes too; ticked again alone, it is the source.
            (vm, t, h) = Open([top], [videos], homeFirst);
            t.IsChecked = false;
            Assert.False(h.IsChecked);
            Is(vm, [], []);
            h.IsChecked = true;
            Is(vm, [home], []);
            // / ticked in a new backup takes everything.
            (vm, t, h) = Open([], [], homeFirst);
            t.IsChecked = true;
            Assert.True(h.IsChecked);
            Is(vm, [top], []);
            // Ticked under / only, then changed under /home: still one folder, not each one inside it.
            (vm, t, h) = Open([], [], homeFirst);
            Child(t, "home").IsChecked = true;
            Is(vm, [home], []);
            Child(Child(h, "me"), "Music").IsChecked = false;
            Is(vm, [home], [Path.Combine(home, "me", "Music")]);
            var music = Path.Combine(home, "me", "Music");
            (vm, t, h) = Open([music], [], homeFirst);
            Child(Child(h, "me"), "Music").IsChecked = false;
            Child(Child(t, "home"), "me").IsChecked = true;
            Is(vm, [Path.Combine(home, "me")], []);
            // A source on the disk, with / opened too: once.
            var me = Path.Combine(home, "me");
            (vm, t, h) = Open([me], [videos], homeFirst);
            Child(Child(t, "home"), "me"); Child(h, "me");
            Is(vm, [me], [videos]);
            Child(h, "you").IsChecked = true;
            vm.ConfirmCommand.Execute(null);
            Assert.Equal(new[] { me, Path.Combine(home, "you") }, vm.Result!.Order());
            Assert.Equal([videos], vm.Exclusions);
        }
    }

    [Fact]
    public void TickTop_UntickOne_IsOneSourceAndOneRule_AndALaterFolderIsBackedUp()
    {
        using var ws = new TempWorkspace("u302-tick-untick");
        var top = Fixture(ws, "Users", "Windows", "Games");
        var vm = new SourceTreePickerViewModel(Array.Empty<string>());
        var root = Root(vm, top);
        root.IsChecked = true;
        Child(root, "Windows").IsChecked = false;

        var (sources, excluded) = Confirm(vm);
        _out.WriteLine("sources = " + string.Join(" | ", sources) + "; excluded = " + string.Join(" | ", excluded));
        Assert.Equal(new[] { top }, sources);
        Assert.Equal(new[] { Path.Combine(top, "Windows") }, excluded);
        Assert.Equal(top, root.Path);
        Assert.Null(root.IsChecked); // Shown partly ticked.

        var filters = PickerExclusions.With("", excluded);
        _out.WriteLine(filters);
        // The folder made after the backup was set up: in. Before U302 the
        // sources were Users and Games, so this was never backed up.
        Directory.CreateDirectory(Path.Combine(top, "MadeLater"));
        Assert.True(BackedUp(sources, filters, Path.Combine(top, "MadeLater", "file.txt")));
        Assert.True(BackedUp(sources, filters, Path.Combine(top, "Users", "me", "a.txt")));
        Assert.False(BackedUp(sources, filters, Path.Combine(top, "Windows", "System32", "x.dll")));
        // A sibling whose name starts the same is not caught by the rule.
        Assert.True(BackedUp(sources, filters, Path.Combine(top, "WindowsApps2", "y.txt")));
    }

    [Fact]
    public void SubfoldersTickedOneByOne_AreSeparateSources_EvenWhenTheyFillTheParent()
    {
        using var ws = new TempWorkspace("u302-one-by-one");
        var top = Fixture(ws, "A", "B");
        var vm = new SourceTreePickerViewModel(Array.Empty<string>());
        var root = Root(vm, top);
        Child(root, "A").IsChecked = true;
        Child(root, "B").IsChecked = true;
        Assert.True(root.IsChecked == true, "Every folder ticked shows the parent ticked.");

        var (sources, excluded) = Confirm(vm);
        Assert.Equal(new[] { Path.Combine(top, "A"), Path.Combine(top, "B") }, sources);
        Assert.Empty(excluded);
        // Owner's rule: a folder made later beside them is not part of the backup.
        Assert.False(BackedUp(sources, "", Path.Combine(top, "MadeLater", "f.txt")));
    }

    [Fact]
    public void Reopened_ShowsTheUntickedFolder_AndSavingUnchangedKeepsTheRule()
    {
        using var ws = new TempWorkspace("u302-reopen");
        var top = Fixture(ws, "Users", "Windows", Path.Combine("Users", "me", "Big"), Path.Combine("Users", "me", "Docs"));
        var big = Path.Combine(top, "Users", "me", "Big");
        var windows = Path.Combine(top, "Windows");

        // Saved without opening the tree: both rules stay.
        var vm = new SourceTreePickerViewModel(new[] { top }, new[] { windows, big });
        var root = Root(vm, top);
        Assert.Null(root.IsChecked);
        var (sources, excluded) = Confirm(vm);
        Assert.Equal(new[] { top }, sources);
        Assert.Equal(new[] { windows, big }.Order(), excluded.Order());

        // Opened down to them: they show unticked, the rest ticked, and
        // saving gives the same answer.
        vm = new SourceTreePickerViewModel(new[] { top }, new[] { windows, big });
        root = Root(vm, top);
        Assert.False(Child(root, "Windows").IsChecked);
        var users = Child(root, "Users");
        Assert.Null(users.IsChecked);
        var me = Child(users, "me");
        Assert.Null(me.IsChecked);
        Assert.False(Child(me, "Big").IsChecked);
        Assert.True(Child(me, "Docs").IsChecked);
        (sources, excluded) = Confirm(vm);
        Assert.Equal(new[] { top }, sources);
        Assert.Equal(new[] { windows, big }.Order(), excluded.Order());
    }

    [Fact]
    public void TickingTheParentAgain_DropsTheRulesBelowIt_EvenWhenNeverShown()
    {
        using var ws = new TempWorkspace("u302-retick");
        var top = Fixture(ws, Path.Combine("Users", "me", "Big"), "Other");
        var big = Path.Combine(top, "Users", "me", "Big");
        var vm = new SourceTreePickerViewModel(new[] { top }, new[] { big });
        var root = Root(vm, top);
        var users = Child(root, "Users");
        Assert.Null(users.IsChecked);
        // A click on a partly ticked box unticks it, a second ticks it whole.
        users.IsChecked = false;
        users.IsChecked = true;
        var (sources, excluded) = Confirm(vm);
        Assert.Equal(new[] { top }, sources);
        Assert.Empty(excluded);
    }

    [Fact]
    public void FolderTickedInsideAnUntickedOne_LeavesOutOnlyItsSiblings_NeverItsParent()
    {
        using var ws = new TempWorkspace("u302-inside");
        var top = Fixture(ws, Path.Combine("Users", "me", "Docs"), Path.Combine("Users", "me", "Videos"), Path.Combine("Users", "Public"), "Windows");
        var vm = new SourceTreePickerViewModel(Array.Empty<string>());
        var root = Root(vm, top);
        root.IsChecked = true;
        var users = Child(root, "Users");
        users.IsChecked = false;
        var docs = Child(Child(users, "me"), "Docs");
        docs.IsChecked = true;

        var (sources, excluded) = Confirm(vm);
        _out.WriteLine("excluded = " + string.Join(" | ", excluded));
        Assert.Equal(new[] { top }, sources);
        Assert.Equal(new[] { Path.Combine(top, "Users", "me", "Videos"), Path.Combine(top, "Users", "Public") }.Order(), excluded.Order());
        var filters = PickerExclusions.With("", excluded);
        Assert.True(BackedUp(sources, filters, Path.Combine(docs.Path, "letter.txt")));
        Assert.False(BackedUp(sources, filters, Path.Combine(top, "Users", "me", "Videos", "v.mp4")));
        // No rule names a folder that holds something ticked.
        Assert.DoesNotContain(excluded, e => PickerPresets.Under(docs.Path, e));
    }

    /// <summary>D:\ with Photos unticked and D:\Photos\2020 added by its path
    /// (U463): OK, with nothing changed, dropped 2020 from the backup.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASourceInsideAnUntickedFolder_StaysOne(bool alone)
    {
        using var ws = new TempWorkspace("u463-inside-unticked");
        var top = Fixture(ws, alone ? ["Photos/2020", "Docs"] : ["Photos/2020", "Photos/2019", "Docs"]);
        var photos = Path.Combine(top, "Photos"); var year = Path.Combine(photos, "2020");
        SourceTreePickerViewModel Open() => new(new[] { top, year }, new[] { photos });

        // Never shown (the drive still loading), and shown.
        var vm = Open();
        vm.Roots.Clear();
        var (sources, excluded) = Confirm(vm);
        Assert.Equal(new[] { top, year }, sources);
        vm = Open();
        var root = Root(vm, top);
        Assert.Null(root.IsChecked);
        Assert.Null(Child(root, "Photos").IsChecked);
        Assert.True(Child(Child(root, "Photos"), "2020").IsChecked);
        if (!alone) Assert.False(Child(Child(root, "Photos"), "2019").IsChecked);
        (sources, excluded) = Confirm(vm);
        Assert.Equal(new[] { top, year }, sources);
        Assert.Equal(new[] { photos }, excluded);

        // Unticked, it goes, and Photos stays left out.
        Child(Child(root, "Photos"), "2020").IsChecked = false;
        Assert.False(Child(root, "Photos").IsChecked);
        (sources, excluded) = Confirm(vm);
        Assert.Equal(new[] { top }, sources);
        Assert.Equal(new[] { photos }, excluded);

        // Photos ticked: all of it is in the drive.
        vm = Open();
        root = Root(vm, top);
        Child(root, "Photos").IsChecked = true;
        (sources, excluded) = Confirm(vm);
        Assert.Equal(new[] { top }, sources);
        Assert.Empty(excluded);
    }

    [Fact]
    public void AFolderTickedThenUntickedWithItsParent_IsNoLongerAPickOfItsOwn()
    {
        using var ws = new TempWorkspace("u302-stale-pick");
        var top = Fixture(ws, Path.Combine("A", "B", "C"), Path.Combine("A", "B", "D"), Path.Combine("A", "E"));
        var vm = new SourceTreePickerViewModel(Array.Empty<string>());
        var root = Root(vm, top);
        var a = Child(root, "A");
        var b = Child(a, "B");
        b.IsChecked = true;   // B picked...
        a.IsChecked = false;  // ...then everything under A unticked...
        Child(b, "C").IsChecked = true; // ...then only C ticked.

        var (sources, excluded) = Confirm(vm);
        Assert.Equal(new[] { Path.Combine(top, "A", "B", "C") }, sources);
        Assert.Empty(excluded);
    }

    /// <summary>U359 (owner, 10 December 2026): "I want to select FTP but not
    /// the CCTV subfolder but if I untick CCTV it also excludes the whole FTP".
    /// Unticking every folder inside a ticked one leaves it partly ticked: it
    /// stays the source, its own files and later folders are backed up.</summary>
    [Fact]
    public void UntickingTheOnlyFolderInsideATickedOne_KeepsItTicked_AndLeavesOutOnlyThatFolder()
    {
        using var ws = new TempWorkspace("u359-ftp-cctv");
        var top = Fixture(ws, Path.Combine("Documents", "FTP", "CCTV", "Camera1"), Path.Combine("Documents", "Crafty"));
        File.WriteAllText(Path.Combine(top, "Documents", "FTP", "upload.txt"), "kept");
        var vm = new SourceTreePickerViewModel(Array.Empty<string>());
        var root = Root(vm, top);
        var documents = Child(root, "Documents");
        var ftp = Child(documents, "FTP");
        ftp.IsChecked = true;
        var cctv = Child(ftp, "CCTV");
        cctv.IsChecked = false;
        Assert.Null(ftp.IsChecked); // Partly ticked, not unticked.
        Assert.Null(documents.IsChecked);

        var (sources, excluded) = Confirm(vm);
        Assert.Equal(new[] { ftp.Path }, sources);
        Assert.Equal(new[] { cctv.Path }, excluded);
        var filters = PickerExclusions.With("", excluded);
        Assert.True(BackedUp(sources, filters, Path.Combine(ftp.Path, "upload.txt")));
        Assert.True(BackedUp(sources, filters, Path.Combine(ftp.Path, "Added later", "new.txt")));
        Assert.False(BackedUp(sources, filters, Path.Combine(cctv.Path, "Camera1", "clip.mp4")));
        Assert.False(BackedUp(sources, filters, Path.Combine(top, "Documents", "Crafty", "x.txt")));

        // The same with FTP ticked through Documents: Documents stays the source.
        var vm2 = new SourceTreePickerViewModel(Array.Empty<string>());
        var documents2 = Child(Root(vm2, top), "Documents");
        documents2.IsChecked = true;
        Child(Child(documents2, "FTP"), "CCTV").IsChecked = false;
        Assert.Null(Child(documents2, "FTP").IsChecked);
        var (sources2, excluded2) = Confirm(vm2);
        Assert.Equal(new[] { documents2.Path }, sources2);
        Assert.Equal(new[] { cctv.Path }, excluded2);

        // Negative: a folder never ticked is unticked again when the one folder
        // ticked inside it is unticked; nothing is backed up.
        var vm3 = new SourceTreePickerViewModel(Array.Empty<string>());
        var ftp3 = Child(Child(Root(vm3, top), "Documents"), "FTP");
        var cctv3 = Child(ftp3, "CCTV");
        cctv3.IsChecked = true;
        Assert.True(ftp3.IsChecked);
        cctv3.IsChecked = false;
        Assert.False(ftp3.IsChecked);
        vm3.ConfirmCommand.Execute(null);
        Assert.True(vm3.Result is null or { Count: 0 });
    }

    [Fact]
    public void EveryFolderUntickedOneByOne_KeepsTheTickedFolder_AndTickingOneBackDropsItsRule()
    {
        using var ws = new TempWorkspace("u302-all-unticked");
        var top = Fixture(ws, "A", "B");
        var vm = new SourceTreePickerViewModel(Array.Empty<string>());
        var root = Root(vm, top);
        root.IsChecked = true;
        Child(root, "A").IsChecked = false;
        Child(root, "B").IsChecked = false;
        Assert.Null(root.IsChecked); // Still ticked itself (U359).
        Child(root, "B").IsChecked = true;
        var (sources, excluded) = Confirm(vm);
        Assert.Equal(new[] { top }, sources);
        Assert.Equal(new[] { Path.Combine(top, "A") }, excluded);
    }

    [Fact]
    public void Rules_NameTheDrive_EscapeGlobCharacters_AndReadBack()
    {
        Assert.Equal("C:/Windows/", PickerExclusions.Rule(@"C:\Windows"));
        Assert.Equal("D:/Data/[[]old] [*]copy[?]/$$tmp/", PickerExclusions.Rule(@"d:\Data\[old] *copy?\$tmp\"));
        Assert.Equal(@"D:\Data\[old] *copy?\$tmp", PickerExclusions.PathOf("D:/Data/[[]old] [*]copy[?]/$$tmp/"));
        Assert.Null(PickerExclusions.Rule(@"C:\"));
        Assert.Null(PickerExclusions.Rule(@"\\server\share\folder"));
        // Another drive's folder of the same name is not left out (a ?: rule would be).
        var rules = FilterTranslator.CompileRules(PickerExclusions.Rule(@"C:\Temp"));
        Assert.True(FilterTranslator.Evaluate(rules, "C:/Temp/a.txt").Excluded);
        Assert.False(FilterTranslator.Evaluate(rules, "D:/Temp/a.txt").Excluded);
        Assert.Null(PickerExclusions.PathOf("?:/Users/*/AppData/Local/Temp/"));
        if (OperatingSystem.IsWindows()) return;
        // U331: on macOS and Linux a folder is named from the top.
        Assert.Equal("/home/me/[[]old] [*]copy[?]/$$tmp/", PickerExclusions.Rule("/home/me/[old] *copy?/$tmp/"));
        Assert.Equal("/home/me/[old] *copy?/$tmp", PickerExclusions.PathOf("/home/me/[[]old] [*]copy[?]/$$tmp/"));
        Assert.Null(PickerExclusions.Rule("/"));
        Assert.Null(PickerExclusions.Rule("relative/folder"));
        Assert.Null(PickerExclusions.Rule(@"/home/me/back\slash"));
        var unix = FilterTranslator.CompileRules(PickerExclusions.Rule("/home/me/Videos"));
        Assert.True(FilterTranslator.Evaluate(unix, "/home/me/Videos/a.mp4").Excluded);
        Assert.False(FilterTranslator.Evaluate(unix, "/home/me/Videos2/a.mp4").Excluded);
        Assert.False(FilterTranslator.Evaluate(unix, "/home/other/Videos/a.mp4").Excluded);
    }

    [Fact]
    public void TheBlock_StaysLast_KeepsOtherRules_AndIsPrunedWithItsSource()
    {
        var own = RecommendedFilters.CustomBlockHeader + "\n!C:/Data/Projects\n" + RecommendedFilters.CustomBlockFooter + "\n";
        var text = PickerExclusions.With(own, new[] { @"C:\Data\Projects\huge", @"D:\Media\cache" });
        _out.WriteLine(text);
        Assert.StartsWith(own.TrimEnd('\n'), text);
        Assert.EndsWith(PickerExclusions.Footer + "\n", text);
        Assert.Equal(new[] { @"C:\Data\Projects\huge", @"D:\Media\cache" }, PickerExclusions.Read(text));
        // Last, so the person's own exception above can't bring it back.
        var compiled = FilterTranslator.CompileRules(text);
        Assert.True(FilterTranslator.Evaluate(compiled, "C:/Data/Projects/huge/f.bin").Excluded);
        Assert.False(FilterTranslator.Evaluate(compiled, "C:/Data/Projects/small/f.txt").Excluded);

        // Recommended exclusions applied afterwards keep it last.
        var merged = RecommendedFilters.MergeIntoFilters(text, RecommendedFilters.RenderBlock(true, true, Array.Empty<RecommendedFilters.CloudSyncFolder>(), new[] { @"C:\" }));
        Assert.EndsWith(PickerExclusions.Footer + "\n", merged.Replace("\r\n", "\n"));
        Assert.Equal(new[] { @"C:\Data\Projects\huge", @"D:\Media\cache" }, PickerExclusions.Read(merged));

        // D:\Media removed from the backup: its rule goes too.
        var pruned = PickerExclusions.Prune(merged, new[] { @"C:\" });
        Assert.Equal(new[] { @"C:\Data\Projects\huge" }, PickerExclusions.Read(pruned));
        // No source left: no block at all; the rest unchanged.
        Assert.DoesNotContain(PickerExclusions.Header, PickerExclusions.Prune(text, Array.Empty<string>()));
        Assert.Contains("!C:/Data/Projects", PickerExclusions.Prune(text, Array.Empty<string>()));
    }

    /// <summary>The same answer checked with restic itself: a dry-run backup
    /// of the ticked folder with the Filters text the picker wrote.</summary>
    [Fact]
    public void Restic_BacksUpALaterFolder_AndLeavesOutTheUntickedOne()
    {
        if (!File.Exists(AppPaths.ResticBinary)) { _out.WriteLine("restic not present: " + AppPaths.ResticBinary); return; }
        using var ws = new TempWorkspace("u302-restic");
        var top = Fixture(ws, "Keep", "Skip", Path.Combine("Partly", "In"), Path.Combine("Partly", "Out"));
        foreach (var f in new[] { "Keep", "Skip", Path.Combine("Partly", "In"), Path.Combine("Partly", "Out") })
            File.WriteAllText(Path.Combine(top, f, "file.txt"), f);
        var vm = new SourceTreePickerViewModel(Array.Empty<string>());
        var root = Root(vm, top);
        root.IsChecked = true;
        Child(root, "Skip").IsChecked = false;
        Child(Child(root, "Partly"), "Out").IsChecked = false;
        var (sources, excluded) = Confirm(vm);
        var filters = PickerExclusions.With(RecommendedFilters.RenderBlock(true, true, Array.Empty<RecommendedFilters.CloudSyncFolder>(), sources), excluded);

        // Made after the backup was set up.
        Directory.CreateDirectory(Path.Combine(top, "MadeLater"));
        File.WriteAllText(Path.Combine(top, "MadeLater", "file.txt"), "later");

        var files = ResticDryRun(ws.Root, top, filters);
        _out.WriteLine("restic would back up: " + string.Join(", ", files));
        Assert.Equal(new[] { "Keep/file.txt", "MadeLater/file.txt", "Partly/In/file.txt" }, files.Order(StringComparer.OrdinalIgnoreCase));
    }

    private static List<string> ResticDryRun(string scratch, string source, string filters)
    {
        var folder = Path.Combine(scratch, "dry-run");
        Directory.CreateDirectory(folder);
        var repo = Path.Combine(folder, "repo");
        var file = Path.Combine(folder, "filters.txt");
        File.WriteAllText(file, filters);
        string Run(params string[] args)
        {
            var start = new ProcessStartInfo(AppPaths.ResticBinary) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in args) start.ArgumentList.Add(a);
            start.Environment["RESTIC_PASSWORD"] = "u302-dry-run";
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, "restic " + string.Join(" ", args) + ": " + stderr);
            return stdout.Result;
        }
        Run("init", "-r", repo, "-q");
        var output = Run("backup", "-r", repo, "--dry-run", "-vv", "--no-scan", FilterTranslator.ExcludeFileFlag, file, source);
        var prefix = OperatingSystem.IsWindows() ? "/" + source.Replace('\\', '/').Replace(":", "") + "/" : source.TrimEnd('/') + "/";
        return output.Split('\n')
            .Select(l => System.Text.RegularExpressions.Regex.Match(l, @"^new\s+(.+?), saved in"))
            .Where(m => m.Success).Select(m => m.Groups[1].Value)
            .Where(p => !p.EndsWith('/') && p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(p => p[prefix.Length..]).ToList();
    }
}
