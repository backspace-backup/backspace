namespace Backspace.Models;

public static class DestinationKindExtensions
{
    /// <summary>True for Dropbox / OneDrive / Google Drive.</summary>
    public static bool IsCloud(this DestinationKind kind) => kind switch
    {
        DestinationKind.DropboxAppScoped  => true,
        DestinationKind.DropboxFullAccess => true,
        DestinationKind.OneDrivePersonal  => true,
        DestinationKind.OneDriveBusiness  => true,
        DestinationKind.GoogleDrive       => true,
        _                                 => false,
    };
}
