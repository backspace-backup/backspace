using System;
using System.IO;
using Backspace.Services;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.ViewModels;

/// <summary>U351: the names a restored version gets, and where it comes from.</summary>
public sealed class ItemVersionsTests
{
    [Fact]
    public void A_copy_is_named_after_its_version_and_never_takes_a_name_in_use()
    {
        var when = new DateTime(2026, 12, 5, 14, 2, 0);
        Assert.Equal("report (2026-12-05 14.02).docx", ItemVersionsViewModel.CopyName("report.docx", when, folder: false));
        Assert.Equal("archive.tar (2026-12-05 14.02).gz", ItemVersionsViewModel.CopyName("archive.tar.gz", when, folder: false));
        Assert.Equal(".gitignore (2026-12-05 14.02)", ItemVersionsViewModel.CopyName(".gitignore", when, folder: false));
        Assert.Equal("Projects v1.2 (2026-12-05 14.02)", ItemVersionsViewModel.CopyName("Projects v1.2", when, folder: true));

        var folder = Directory.CreateTempSubdirectory("backspace-u351-").FullName;
        try
        {
            Assert.Equal(Path.Combine(folder, "a.txt"), ItemVersionsViewModel.FreePath(folder, "a.txt", isFolder: false));
            File.WriteAllText(Path.Combine(folder, "a.txt"), "");
            Directory.CreateDirectory(Path.Combine(folder, "a (2).txt"));
            Assert.Equal(Path.Combine(folder, "a (3).txt"), ItemVersionsViewModel.FreePath(folder, "a.txt", isFolder: false));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// <summary>U463: an older version of a whole drive, restored in another
    /// folder, was written onto the drive itself: "D:\" replaced the folder.</summary>
    [Fact]
    public void A_whole_drive_restored_in_another_folder_goes_there()
    {
        Assert.Equal("report.docx", ItemVersionsViewModel.NameToPlace(Path.Combine(Path.GetTempPath(), "report.docx")));
        Assert.Equal("root", ItemVersionsViewModel.NameToPlace("/"));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("D", ItemVersionsViewModel.NameToPlace(@"D:\"));
            Assert.Equal("photos", ItemVersionsViewModel.NameToPlace(@"\\nas\photos"));
        }
        var chosen = Path.Combine(Path.GetTempPath(), "Recovered");
        var root = Path.GetPathRoot(Path.GetTempPath())!;
        var item = new ItemVersionsViewModel(root, new Backspace.Models.Backup { SourcePaths = { root } }, root, _ => System.Threading.Tasks.Task.CompletedTask) { OtherFolder = chosen };
        Assert.Equal(chosen, Path.GetDirectoryName(ItemVersionsViewModel.FreePath(chosen, item.PlaceName, isFolder: true)));
        Assert.Contains(item.PlaceName, item.ElsewhereHelp);
        Assert.False(Path.IsPathRooted(item.BesideName));
    }

    [Fact]
    public void Relative_paths_and_times_read_as_a_person_says_them()
    {
        var source = Path.Combine(Path.GetTempPath(), "Docs");
        Assert.Equal("", ItemVersionsViewModel.Relative(source, source + Path.DirectorySeparatorChar));
        Assert.Equal("a/b.txt", ItemVersionsViewModel.Relative(source, Path.Combine(source, "a", "b.txt")));
        // U409: on a drive or "/" the name starts right after the separator,
        // not one letter later ("hatsApp Image…" was looked for).
        var root = Path.GetPathRoot(Path.GetTempPath())!;
        Assert.Equal("WhatsApp Image.jpeg", ItemVersionsViewModel.Relative(root, Path.Combine(root, "WhatsApp Image.jpeg")));
        Assert.Equal("a/b.txt", ItemVersionsViewModel.Relative(root, Path.Combine(root, "a", "b.txt")));
        Assert.Equal("", ItemVersionsViewModel.Relative(root, root));
        Assert.Equal(("a", "b.txt"), ItemVersionsViewModel.Split("a/b.txt"));
        Assert.Equal(("", "b.txt"), ItemVersionsViewModel.Split("b.txt"));

        var now = new DateTime(2026, 12, 8, 16, 0, 0);
        Assert.StartsWith("Today ", HumanFormat.When(now.AddHours(-2), now));
        Assert.StartsWith("Yesterday ", HumanFormat.When(now.AddDays(-1), now));
        Assert.StartsWith("Sat 5 Dec ", HumanFormat.When(new DateTime(2026, 12, 5, 9, 0, 0), now));
        Assert.StartsWith("5 Nov ", HumanFormat.When(new DateTime(2026, 11, 5, 9, 0, 0), now));
        Assert.StartsWith("5 Nov 2025 ", HumanFormat.When(new DateTime(2025, 11, 5, 9, 0, 0), now));
    }

    [Fact]
    public void A_restored_version_takes_its_place_without_replacing_anything()
    {
        var parent = Directory.CreateTempSubdirectory("backspace-u351-").FullName;
        try
        {
            var final = Path.Combine(parent, "report (copy).txt");
            var staging = ItemPlacement.StagingFor(final);
            Assert.Equal(parent, Path.GetDirectoryName(staging));
            Directory.CreateDirectory(Path.Combine(staging, "notes"));
            File.WriteAllText(Path.Combine(staging, "notes", "report.txt"), "old");
            Assert.Equal(final, ItemPlacement.Place(staging, "notes/report.txt", final));
            Assert.Equal("old", File.ReadAllText(final));

            // Something took the name meanwhile: nothing is replaced.
            File.WriteAllText(Path.Combine(staging, "notes", "report.txt"), "older");
            Assert.Throws<IOException>(() => ItemPlacement.Place(staging, "notes/report.txt", final));
            Assert.Equal("old", File.ReadAllText(final));
            ItemPlacement.Remove(staging);
            Assert.False(Directory.Exists(staging));
            // Only its own folder is ever removed.
            var other = Directory.CreateDirectory(Path.Combine(parent, "notes")).FullName;
            ItemPlacement.Remove(other);
            Assert.True(Directory.Exists(other));
        }
        finally { Directory.Delete(parent, recursive: true); }
    }
}
