using System;
using System.IO;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>Folders Backspace made are deleted even when a sync program marked
/// them read-only (U434: update folders stayed behind on a computer where every
/// folder had that mark, "Access to the path is denied" at each start).</summary>
public sealed class OwnFolderTests
{
    private static string Marked(TempWorkspace temp)
    {
        var root = Path.Combine(temp.Root, "own");
        var inner = Directory.CreateDirectory(Path.Combine(root, "work", "previous"));
        File.WriteAllText(Path.Combine(inner.FullName, "Backspace.exe"), "old");
        File.SetAttributes(Path.Combine(inner.FullName, "Backspace.exe"), FileAttributes.ReadOnly);
        foreach (var folder in new[] { inner.FullName, inner.Parent!.FullName, root })
            new DirectoryInfo(folder).Attributes |= FileAttributes.ReadOnly;
        return root;
    }

    [Fact]
    public void A_tree_marked_read_only_is_deleted()
    {
        PlatformTest.WindowsOnly("folders marked read-only; elsewhere .NET shows the owner's write permission so");
        using var temp = new TempWorkspace("own-folder");
        var root = Marked(temp);
        // The bug itself: .NET alone is refused.
        Assert.ThrowsAny<Exception>(() => Directory.Delete(root, recursive: true));
        OwnFolder.Delete(root);
        Assert.False(Directory.Exists(root));
    }

    /// <summary>The laptop's own case: the folders are marked, the files in
    /// them are not. .NET reports that refusal differently.</summary>
    [Theory, InlineData(true), InlineData(false)]
    public void Folders_marked_read_only_without_marked_files_are_deleted(bool recursive)
    {
        PlatformTest.WindowsOnly("folders marked read-only");
        using var temp = new TempWorkspace("own-folder-only");
        var root = Directory.CreateDirectory(Path.Combine(temp.Root, "own")).FullName;
        if (recursive)
        {
            var inner = Directory.CreateDirectory(Path.Combine(root, "incoming"));
            File.WriteAllText(Path.Combine(inner.FullName, "a.dll"), "a");
            inner.Attributes |= FileAttributes.ReadOnly;
        }
        new DirectoryInfo(root).Attributes |= FileAttributes.ReadOnly;
        Assert.ThrowsAny<Exception>(() => Directory.Delete(root, recursive));
        OwnFolder.Delete(root, recursive);
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void A_link_inside_is_removed_and_what_it_names_is_left_alone()
    {
        PlatformTest.WindowsOnly("folders marked read-only");
        using var temp = new TempWorkspace("own-folder-link");
        var outside = Directory.CreateDirectory(Path.Combine(temp.Root, "documents")).FullName;
        var kept = Path.Combine(outside, "letter.txt");
        File.WriteAllText(kept, "mine");
        File.SetAttributes(kept, FileAttributes.ReadOnly);
        new DirectoryInfo(outside).Attributes |= FileAttributes.ReadOnly;
        try
        {
            var root = Marked(temp);
            PlatformTest.LinkFolder(Path.Combine(root, "work", "linked"), outside);

            OwnFolder.Delete(root);

            Assert.False(Directory.Exists(root));
            Assert.Equal("mine", File.ReadAllText(kept));
            Assert.True(File.GetAttributes(kept).HasFlag(FileAttributes.ReadOnly));
            Assert.True(File.GetAttributes(outside).HasFlag(FileAttributes.ReadOnly));
        }
        finally
        {
            File.SetAttributes(kept, FileAttributes.Normal);
            new DirectoryInfo(outside).Attributes &= ~FileAttributes.ReadOnly;
        }
    }

    [Fact]
    public void A_folder_with_something_in_it_is_not_deleted_as_an_empty_one()
    {
        using var temp = new TempWorkspace("own-folder-filled");
        var root = Directory.CreateDirectory(Path.Combine(temp.Root, "filled")).FullName;
        File.WriteAllText(Path.Combine(root, "a.txt"), "a");
        Assert.ThrowsAny<IOException>(() => OwnFolder.Delete(root, recursive: false));
        Assert.True(File.Exists(Path.Combine(root, "a.txt")));
    }

    [Fact]
    public void A_refusal_for_another_reason_still_reaches_the_caller()
    {
        PlatformTest.WindowsOnly("an open file can be deleted elsewhere");
        using var temp = new TempWorkspace("own-folder-open");
        var root = Marked(temp);
        var program = Path.Combine(root, "work", "previous", "Backspace.exe");
        using (new FileStream(program, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.ThrowsAny<Exception>(() => OwnFolder.Delete(root));
        Assert.True(File.Exists(program));
        OwnFolder.Delete(root);
        Assert.False(Directory.Exists(root));
    }
}
