using Backspace.Models;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.Models;

/// <summary>U284 (owner, 29 November 2026): "Why does local_dropbox still
/// show M:\... in 1 Destination instead of the \... (My Passsport)". The
/// card's pill shows an external drive as Windows names a path on a named
/// drive; the saved path keeps the letter the drive had when it was picked.</summary>
public sealed class DestinationShownLocationTests
{
    [Fact]
    public void An_external_drive_shows_its_folder_from_the_root_with_its_name()
    {
        // local_dropbox as saved on the owner's laptop.
        var any = new Destination { Kind = DestinationKind.ExternalDrive, PathOrSubpath = @"M:\Backup\Backspace\local_dropbox", ExpectedVolumeLabel = "My Passport" };
        Assert.Equal(@"\Backup\Backspace\local_dropbox (My Passport)", any.ShownLocation);
        var pill = new BackupCardViewModel.DestinationPill("d", "External", DestinationKind.ExternalDrive, "", any.ShownLocation);
        Assert.Equal(@"\Backup\Backspace\local_dropbox (My Passport)", pill.DisplayLabel);
        // A letter asked for: shown with it.
        var lettered = new Destination { Kind = DestinationKind.ExternalDrive, PathOrSubpath = @"M:\Backup\x", ExpectedDriveLetter = "E", ExpectedVolumeLabel = "My Passport" };
        Assert.Equal(@"E:\Backup\x (My Passport)", lettered.ShownLocation);
        // A drive without a name: its letter only.
        var unnamed = new Destination { Kind = DestinationKind.ExternalDrive, PathOrSubpath = @"F:\Backups", ExpectedDriveLetter = "F:" };
        Assert.Equal(@"F:\Backups", unnamed.ShownLocation);
        // On macOS and Linux the path names the drive (U438: it read "\Volumes/My Passport/Backups (My Passport)").
        var mac = new Destination { Kind = DestinationKind.ExternalDrive, PathOrSubpath = "/Volumes/My Passport/Backups", ExpectedVolumeLabel = "My Passport" };
        Assert.Equal("/Volumes/My Passport/Backups", mac.ShownLocation);
        // The negative case: a local folder keeps its own path.
        var local = new Destination { Kind = DestinationKind.LocalFolder, PathOrSubpath = @"D:\à supprimer\Backspace" };
        Assert.Equal(@"D:\à supprimer\Backspace", local.ShownLocation);
    }
}
