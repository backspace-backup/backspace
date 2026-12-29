using System;
using System.IO;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Tests.Scenarios;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.ViewModels;

/// <summary>U463 (code review, 29 December 2026): what the destination editor
/// does with a folder on another drive than the letter set, and with one that
/// isn't given in full.</summary>
[Collection(ScenarioCollection.Name)]
public sealed class DestinationFolderTests
{
    private static DestinationEditorViewModel External(bool isNew = false) => new(new Destination
    {
        Name = "Drive " + Guid.NewGuid().ToString("N"), Kind = DestinationKind.ExternalDrive, ExpectedDriveLetter = "X:",
        PathOrSubpath = isNew ? null : @"X:\Backup\old",
    }, isNew);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_folder_on_another_letter_is_not_saved_until_one_of_them_changes(bool typed)
    {
        if (!DestinationEditorViewModel.UsesDriveLetters) return;
        foreach (var isNew in new[] { false, true })
        {
            DestinationEditorViewModel Fill()
            {
                var vm = External(isNew);
                const string folder = @"Y:\Backup\new";
                if (typed) for (var i = 1; i <= folder.Length; i++) vm.DriveFolder = folder[..i];
                else vm.DriveFolder = folder;
                Assert.StartsWith("This folder is on Y:", vm.PathError);
                return vm;
            }
            using (var vm = Fill())
            {
                Assert.Null(await vm.SaveAsync());
                Assert.StartsWith("This folder is on Y:", vm.PathError);
            }
            // The letter cleared, as the message says, or changed: the folder as typed.
            foreach (var letter in new[] { "", "y", "Y:" })
                using (var vm = Fill())
                {
                    vm.ExpectedDriveLetter = letter;
                    if (letter == "") vm.ExpectedVolumeLabel = "My drive";
                    Assert.Equal(@"Y:\Backup\new", vm.PathOrSubpath);
                    Assert.Equal(@"Backup\new", vm.DriveFolder);
                    Assert.True(vm.ValidateForm(), vm.SummaryError);
                }
            // Or the folder corrected.
            using (var vm = Fill())
            {
                vm.DriveFolder = @"Backup\third";
                Assert.True(vm.ValidateForm(), vm.SummaryError);
                Assert.Equal(@"X:\Backup\third", vm.PathOrSubpath);
            }
        }
    }

    /// <summary>The drive is known by its name: always so on macOS and Linux.</summary>
    [Fact]
    public void A_folder_typed_from_a_drive_of_another_name_is_refused()
    {
        var reader = DestinationEditorViewModel.VolumeLabelReader;
        var windows = DestinationEditorViewModel.UsesDriveLetters;
        string On(string drive) => windows ? (drive == "Photos" ? @"Y:\" : @"X:\") : Backspace.Services.Platform.Unix.UnixDrives.DefaultRoot(drive);
        try
        {
            if (windows) DestinationEditorViewModel.VolumeLabelReader = root => root.StartsWith('Y') ? "Photos" : "Mine";
            using var vm = new DestinationEditorViewModel(new Destination { Name = "Drive " + Guid.NewGuid().ToString("N"), Kind = DestinationKind.ExternalDrive, ExpectedVolumeLabel = "Mine", PathOrSubpath = On("Mine") + "old" }, false);
            vm.DriveFolder = On("Photos") + "new";
            Assert.Contains("Photos", vm.PathError);
            Assert.False(vm.ValidateForm());
            Assert.Contains("Photos", vm.PathError);
            // The drive's name corrected: the folder as typed.
            vm.ExpectedVolumeLabel = "Photos";
            Assert.True(vm.ValidateForm(), vm.SummaryError);
            Assert.Equal((On("Photos") + "new", "new"), (vm.PathOrSubpath, vm.DriveFolder));
            // The right drive, typed whole.
            vm.DriveFolder = On("Photos") + "third";
            Assert.True(vm.ValidateForm(), vm.SummaryError);
            Assert.Equal((On("Photos") + "third", "third"), (vm.PathOrSubpath, vm.DriveFolder));
        }
        finally { DestinationEditorViewModel.VolumeLabelReader = reader; }
    }

    [Fact]
    public void A_folder_must_be_given_in_full()
    {
        foreach (var part in new[] { "Backups", Path.Combine("some", "folder"), "." })
        {
            using var vm = new DestinationEditorViewModel(new Destination(), true) { Kind = DestinationKind.LocalFolder, PathOrSubpath = part };
            Assert.False(vm.ValidateForm());
            Assert.StartsWith("Enter the whole path of the folder, such as", vm.PathError);
            vm.PathOrSubpath = Path.Combine(Path.GetTempPath(), "whole");
            Assert.True(vm.ValidateForm(), vm.SummaryError);
        }
        // One saved so before is left alone until its folder changes.
        using var saved = new DestinationEditorViewModel(new Destination { Name = "Old", Kind = DestinationKind.LocalFolder, PathOrSubpath = "Backups" }, false);
        Assert.True(saved.ValidateForm(), saved.SummaryError);
        saved.PathOrSubpath = "Backups2";
        Assert.False(saved.ValidateForm());

        using var home = new DestinationEditorViewModel(new Destination(), true) { Kind = DestinationKind.LocalFolder, PathOrSubpath = "~/Backups" };
        if (OperatingSystem.IsWindows()) { Assert.False(home.ValidateForm()); return; }
        Assert.True(home.ValidateForm(), home.SummaryError);
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Backups"), home.PathOrSubpath);
    }

    [Fact]
    public void The_subfolder_filled_in_for_a_cloud_is_not_taken_for_a_folder_of_this_PC()
    {
        using var vm = new DestinationEditorViewModel(new Destination { Kind = DestinationKind.DropboxAppScoped }, true);
        vm.ValidateForm(); // Save, not signed in.
        Assert.StartsWith("backspace-", vm.PathOrSubpath);
        vm.Kind = DestinationKind.LocalFolder;
        Assert.Equal("", vm.PathOrSubpath);
        // Looked at another type and came back: the same place in the cloud.
        var id = new Destination();
        foreach (var isNew in new[] { false, true })
        {
            using var saved = new DestinationEditorViewModel(new Destination { Id = id.Id, Name = "Dropbox - mine", Kind = DestinationKind.DropboxAppScoped, PathOrSubpath = "backspace-" + id.Id[..8] }, isNew);
            saved.Kind = DestinationKind.LocalFolder;
            Assert.Equal("", saved.PathOrSubpath);
            saved.Kind = DestinationKind.NetworkShare;
            saved.Kind = DestinationKind.DropboxAppScoped;
            Assert.Equal("backspace-" + id.Id[..8], saved.PathOrSubpath);
        }
        // A cloud's subfolder with another name is no folder of this PC either.
        using (var named = new DestinationEditorViewModel(new Destination { Name = "Dropbox - mine", Kind = DestinationKind.DropboxAppScoped, PathOrSubpath = "Mine" }, false))
        {
            named.Kind = DestinationKind.LocalFolder;
            Assert.False(named.ValidateForm());
        }
        // One the person typed stays.
        vm.Kind = DestinationKind.DropboxAppScoped;
        vm.PathOrSubpath = "Mine";
        vm.Kind = DestinationKind.OneDrivePersonal;
        Assert.Equal("Mine", vm.PathOrSubpath);
    }
}
