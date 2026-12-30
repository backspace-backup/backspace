using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Backspace.Services;
using Backspace.Services.Platform.Unix;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U455 (GitHub issue #4, finding 4): on macOS and Linux a restored
/// item was moved by its path after a check for links; a folder swapped for a
/// link in between could lead it elsewhere. Windows has HandleRenameTests and
/// SafeTreeDeleteTests for the same.</summary>
public sealed class UnixLinkSafeTests
{
    private static void UnixOnly() => Assert.SkipWhen(OperatingSystem.IsWindows(), "macOS and Linux only: Windows moves by handle (HandleRenameTests)");

    [Fact]
    public void Moves_a_restored_item_and_never_replaces_one()
    {
        UnixOnly();
        using var ws = new TempWorkspace("unix-move");
        string from = ws.Sub("staging"), to = ws.Sub("restore");
        string staged = Path.Combine(from, "résumé $1.txt"), there = Path.Combine(to, "résumé $1.txt");
        File.WriteAllText(staged, "restored");
        Assert.True(UnixLinkSafe.Move(staged, there));
        Assert.Equal("restored", File.ReadAllText(there));
        Assert.False(File.Exists(staged));
        File.WriteAllText(staged, "second");
        Assert.Contains("An item appeared", Assert.Throws<IOException>(() => UnixLinkSafe.Move(staged, there)).Message);
        Assert.Equal("restored", File.ReadAllText(there));
        Assert.Equal("second", File.ReadAllText(staged));
        // A link is moved as it is, also one that leads nowhere, and a link in the way is not replaced.
        var link = Path.Combine(from, "link");
        File.CreateSymbolicLink(link, "nowhere");
        Assert.True(UnixLinkSafe.Move(link, Path.Combine(to, "link")));
        Assert.Equal("nowhere", new FileInfo(Path.Combine(to, "link")).LinkTarget);
        Assert.Throws<IOException>(() => UnixLinkSafe.Move(staged, Path.Combine(to, "link")));
        Assert.Throws<FileNotFoundException>(() => UnixLinkSafe.Move(Path.Combine(from, "gone"), Path.Combine(to, "gone")));
        Assert.Throws<DirectoryNotFoundException>(() => UnixLinkSafe.Move(staged, Path.Combine(to, "no such folder", "x")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the link is above the item's folder
    public void A_folder_swapped_for_a_link_is_refused_on_both_sides(bool above)
    {
        UnixOnly();
        using var ws = new TempWorkspace("unix-swapped");
        string root = ws.Sub("restore"), owner = ws.Sub("owner");
        var inner = above ? Path.Combine("a", "b") : "a";
        Directory.CreateDirectory(Path.Combine(owner, "b"));
        File.WriteAllText(Path.Combine(owner, above ? "b" : "", "notes.txt"), "the owner's file");
        Directory.CreateSymbolicLink(Path.Combine(root, "a"), owner);
        // Nothing of the owner's is taken away,
        var taken = Path.Combine(root, "taken.txt");
        Assert.Contains("linked folder", Assert.Throws<IOException>(() => UnixLinkSafe.Move(Path.Combine(root, inner, "notes.txt"), taken)).Message);
        Assert.False(File.Exists(taken));
        Assert.Equal("the owner's file", File.ReadAllText(Path.Combine(owner, above ? "b" : "", "notes.txt")));
        // and nothing is put among their files.
        var planted = Path.Combine(root, "planted.txt");
        File.WriteAllText(planted, "planted");
        Assert.Throws<IOException>(() => UnixLinkSafe.Move(planted, Path.Combine(root, inner, "planted.txt")));
        Assert.True(File.Exists(planted));
        Assert.False(File.Exists(Path.Combine(owner, above ? "b" : "", "planted.txt")));
    }

    [Fact]
    public void Deleting_the_temporary_copies_never_goes_through_a_link()
    {
        UnixOnly();
        using var ws = new TempWorkspace("unix-delete");
        string root = ws.Sub("staging"), owner = ws.Sub("owner");
        File.WriteAllText(Path.Combine(owner, "notes.txt"), "the owner's file");
        Directory.CreateDirectory(Path.Combine(root, "deep", "er", "é"));
        File.WriteAllText(Path.Combine(root, "deep", "er", "é", "x.txt"), "x");
        Directory.CreateSymbolicLink(Path.Combine(root, "deep", "to-owner"), owner);
        File.CreateSymbolicLink(Path.Combine(root, "nowhere"), "gone");
        UnixLinkSafe.DeleteTree(root);
        Assert.False(Directory.Exists(root));
        Assert.Equal("the owner's file", File.ReadAllText(Path.Combine(owner, "notes.txt")));
        UnixLinkSafe.DeleteTree(root); // already gone
        // The temporary folder itself swapped for a link: the link goes.
        Directory.CreateSymbolicLink(root, owner);
        UnixLinkSafe.DeleteTree(root);
        Assert.Null(new DirectoryInfo(root).LinkTarget);
        Assert.True(File.Exists(Path.Combine(owner, "notes.txt")));
        // A folder above it swapped for a link: refused.
        var away = ws.Sub("away");
        Directory.CreateDirectory(Path.Combine(away, "staging"));
        var door = Path.Combine(ws.Root, "door");
        Directory.CreateSymbolicLink(door, away);
        Assert.Throws<IOException>(() => UnixLinkSafe.DeleteTree(Path.Combine(door, "staging")));
        Assert.True(Directory.Exists(Path.Combine(away, "staging")));
    }

    /// <summary>A restore check removing its folder while another Backspace
    /// starts and removes it too: neither may fail (U463).</summary>
    [Fact]
    public void Two_deleting_the_same_folder_at_once_both_succeed()
    {
        UnixOnly();
        using var ws = new TempWorkspace("unix-delete-twice");
        for (var round = 0; round < 40; round++)
        {
            var root = ws.Sub("staging");
            for (var i = 0; i < 60; i++) Directory.CreateDirectory(Path.Combine(root, "a" + i, "b", "c"));
            Task.WaitAll(Enumerable.Range(0, 2).Select(_ => Task.Factory.StartNew(() => UnixLinkSafe.DeleteTree(root), TaskCreationOptions.LongRunning)).ToArray());
            Assert.False(Directory.Exists(root));
        }
    }

    [Fact]
    public void Another_disk_inside_the_restore_folder_is_said_and_nothing_is_moved()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && Directory.Exists("/dev/shm"), "Linux only: /dev/shm is always another file system");
        using var ws = new TempWorkspace("unix-other-disk");
        var source = Path.Combine(ws.Sub("staging"), "a.txt");
        File.WriteAllText(source, "a");
        var elsewhere = "/dev/shm/backspace-test-" + Guid.NewGuid().ToString("N");
        Assert.SkipWhen(File.Exists("/proc/mounts") && ws.Root.StartsWith("/dev/shm", StringComparison.Ordinal), "the temporary folder is there itself");
        Assert.False(UnixLinkSafe.Move(source, elsewhere));
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(elsewhere));
    }
}
