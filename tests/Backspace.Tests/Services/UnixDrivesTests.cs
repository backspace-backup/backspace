using System;
using System.IO;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Services.Platform.Unix;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U341: on macOS and Linux an external drive has no letter. It is
/// the folder named after it where the system mounts it, and Backspace finds
/// it by that name wherever it is mounted this time.</summary>
[Collection("UnixDrives")]
public sealed class UnixDrivesTests
{
    [Fact]
    public void A_path_on_a_drive_splits_into_its_drive_and_folder()
    {
        var savedUser = UnixDrives.User;
        UnixDrives.User = "bob";
        try
        {
            Assert.Equal(("/Volumes/My Passport/", "My Passport", "Backups/Backspace"), UnixDrives.Split("/Volumes/My Passport/Backups/Backspace/", mac: true));
            Assert.Equal(("/media/bob/Passport/", "Passport", "Backups"), UnixDrives.Split("/media/bob/Passport/Backups", mac: false));
            Assert.Equal(("/run/media/bob/Passport/", "Passport", ""), UnixDrives.Split("/run/media/bob/Passport", mac: false));
            Assert.Equal(("/mnt/usb/", "usb", "x"), UnixDrives.Split("/mnt/usb/x", mac: false));
            // /media/bob is the folder of bob's drives, not a drive.
            Assert.Null(UnixDrives.Split("/media/bob", mac: false).Root);
            Assert.Null(UnixDrives.Split("/home/bob/Backups", mac: false).Root);
            Assert.Null(UnixDrives.Split("/Users/bob/Backups", mac: true).Root);
            Assert.Equal("/Volumes/Passport/", UnixDrives.DefaultRoot("Passport", mac: true));
            Assert.Equal("/media/bob/Passport/", UnixDrives.DefaultRoot("Passport", mac: false));
        }
        finally { UnixDrives.User = savedUser; }
    }

    [Fact]
    public void A_drive_is_found_by_its_name_wherever_it_is_mounted()
    {
        var (savedUser, savedMounted) = (UnixDrives.User, UnixDrives.IsMounted);
        UnixDrives.User = "bob";
        try
        {
            UnixDrives.IsMounted = f => f == "/run/media/bob/Passport";
            Assert.Equal("/run/media/bob/Passport/", UnixDrives.Root("Passport", mac: false));
            // A folder of that name that isn't a mounted drive is not the drive:
            // nothing is written to the system disk while it is unplugged.
            UnixDrives.IsMounted = _ => false;
            Assert.Null(UnixDrives.Root("Passport", mac: false));
            Assert.Null(UnixDrives.Root("../etc", mac: false));
        }
        finally { (UnixDrives.User, UnixDrives.IsMounted) = (savedUser, savedMounted); }
    }

    /// <summary>U438: a share that isn't mounted looks like an ordinary folder.</summary>
    [Fact]
    public void A_share_is_mounted_when_its_folder_is_not_on_the_computers_own_disk()
    {
        var saved = UnixDrives.MountOf;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        try
        {
            string folder = "/mnt/nas", type = "cifs", homeFolder = "/home";
            UnixDrives.MountOf = path => path == home ? (homeFolder, type) : (folder, type);
            Assert.False(UnixDrives.ShareNotMounted("/mnt/nas/backups"));
            (folder, type) = ("/", "ext4");
            Assert.True(UnixDrives.ShareNotMounted("/mnt/nas/backups"));
            (folder, type) = ("/mnt/nas", "autofs");      // the automatic mount's stand-in
            Assert.True(UnixDrives.ShareNotMounted("/mnt/nas/backups"));
            (folder, type) = ("/home", "ext4");           // ~/nas, with home on a disk of its own
            Assert.True(UnixDrives.ShareNotMounted("/home/bob/nas"));
            (folder, type) = ("/home", "nfs4");           // home folders on a server
            Assert.False(UnixDrives.ShareNotMounted("/home/bob/backups"));
            (folder, type) = ("/mnt/data", "ext4");       // a second disk
            Assert.False(UnixDrives.ShareNotMounted("/mnt/data/backups"));
        }
        finally { UnixDrives.MountOf = saved; }
        if (OperatingSystem.IsWindows()) return;
        // This system's own list of mounts.
        Assert.Equal("/", UnixDrives.MountOf("/").Folder);
        Assert.True(UnixDrives.ShareNotMounted("/no-such-folder-" + Guid.NewGuid().ToString("N") + "/backups"));
        var other = OperatingSystem.IsMacOS() ? "/dev" : "/proc";
        Assert.Equal(other, UnixDrives.MountOf(other + "/nothing-here").Folder);
        Assert.NotEqual("", UnixDrives.MountOf(other).Type);
        Assert.False(UnixDrives.ShareNotMounted(other + "/backups"));
    }

    /// <summary>On this system: the drive is looked for by its name, and a
    /// backup to it waits while it isn't mounted.</summary>
    [Fact]
    public void An_unplugged_drive_is_not_attached_and_a_plugged_one_is_used_where_it_is()
    {
        if (OperatingSystem.IsWindows()) return;
        var savedMounted = UnixDrives.IsMounted;
        try
        {
            UnixDrives.IsMounted = _ => false;
            Assert.Equal(VolumeDetector.Verdict.DriveNotAttached, VolumeDetector.Check(null, "Passport").Verdict);
            UnixDrives.IsMounted = f => f.EndsWith("/Passport", StringComparison.Ordinal) && f.StartsWith(UnixDrives.Parents(OperatingSystem.IsMacOS())[0], StringComparison.Ordinal);
            var found = VolumeDetector.Check(null, "Passport");
            Assert.Equal(VolumeDetector.Verdict.Mounted, found.Verdict);
            Assert.Equal(UnixDrives.DefaultRoot("Passport"), found.MountedRoot);
            // A letter from an imported Windows setup is ignored.
            Assert.Equal(VolumeDetector.Verdict.Mounted, VolumeDetector.Check("E:", null).Verdict);

            var vm = new DestinationEditorViewModel(new Destination { Kind = DestinationKind.ExternalDrive, Name = "Passport" }, isNew: false);
            vm.PathOrSubpath = UnixDrives.DefaultRoot("Passport") + "Backups/Backspace";
            Assert.Equal("Passport", vm.ExpectedVolumeLabel);
            Assert.Equal("Backups/Backspace", vm.DriveFolder);
            Assert.Equal(UnixDrives.DefaultRoot("Passport"), vm.DriveRootLabel);
            Assert.False(DestinationEditorViewModel.UsesDriveLetters);
            Assert.DoesNotContain("letter", vm.VolumeMatchSummary);
            Assert.DoesNotContain("Windows", DestinationEditorViewModel.VolumeMatchHelp);
        }
        finally { UnixDrives.IsMounted = savedMounted; }
    }
}
