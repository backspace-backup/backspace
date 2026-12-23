using System;
using System.IO;
using Backspace.Models;
using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U367: why a destination can't be read, in plain words, and the
/// one thing to do about it.</summary>
[Collection(Scenarios.ScenarioCollection.Name)]
public sealed class DestinationTroubleTests : IDisposable
{
    public DestinationTroubleTests() => DestinationTrouble.OnlineOverride = () => true;
    public void Dispose() => DestinationTrouble.OnlineOverride = null;
    private static string Other(string text) => "Something went wrong: " + text;
    private static readonly Destination Dropbox = new() { Name = "My Dropbox", Kind = DestinationKind.DropboxAppScoped, PathOrSubpath = "Backups" };

    [Fact]
    public void A_drive_that_is_not_connected_is_known_without_reading_anything()
    {
        var drive = new Destination { Name = "USB", Kind = DestinationKind.ExternalDrive, PathOrSubpath = "Backups", ExpectedVolumeLabel = "NOT-A-DRIVE-HERE" };
        var trouble = DestinationTrouble.Known(drive)!;
        Assert.Equal("The drive «NOT-A-DRIVE-HERE» isn't connected.", trouble.Reason);
        Assert.True(trouble.Away);
        Assert.Equal("Try again", trouble.ActionLabel);
        Assert.StartsWith("The drive «NOT-A-DRIVE-HERE» isn't connected. Below is what it held on ", trouble.WithSavedList(DateTime.UtcNow));
        // Whatever restic said about it.
        Assert.Equal(trouble.Reason, DestinationTrouble.Of(drive, new IOException("Fatal: unable to open config file"), Other).Reason);
    }

    [Fact]
    public void No_network_is_said_for_a_cloud_destination_only()
    {
        DestinationTrouble.OnlineOverride = () => false;
        Assert.Equal("This computer isn't connected to a network.", DestinationTrouble.Known(Dropbox)!.Reason);
        Assert.Null(DestinationTrouble.Known(new() { Name = "Disk", Kind = DestinationKind.LocalFolder, PathOrSubpath = Path.GetTempPath() }));
        DestinationTrouble.OnlineOverride = () => true;
        Assert.Null(DestinationTrouble.Known(Dropbox));
    }

    [Fact]
    public void A_folder_that_is_gone_is_named()
    {
        var gone = Path.Combine(Path.GetTempPath(), "backspace-gone-" + Guid.NewGuid().ToString("N"));
        var trouble = DestinationTrouble.Of(new() { Name = "Disk", Kind = DestinationKind.LocalFolder, PathOrSubpath = gone }, new IOException("Fatal: repository does not exist"), Other);
        Assert.Equal($"The folder {gone} can't be found.", trouble.Reason);
        Assert.True(trouble.Away);
    }

    [Fact]
    public void An_expired_sign_in_asks_to_sign_in_again_and_a_wrong_password_to_open_the_destination()
    {
        var expired = DestinationTrouble.Of(Dropbox, new EngineAuthFailedException("couldn't fetch token: invalid_grant: maybe token expired?"), Other);
        Assert.Equal(("The sign-in to Dropbox has expired or was withdrawn.", TroubleAction.SignInAgain, false), (expired.Reason, expired.Action, expired.Away));
        Assert.Equal("Sign in again", expired.ActionLabel);
        var password = DestinationTrouble.Of(Dropbox, new EngineAuthFailedException("wrong password or no key found"), Other);
        Assert.Equal(TroubleAction.OpenDestination, password.Action);
        Assert.Contains("wrong password or no key found", password.Reason);
        Assert.Equal("Open this destination", password.ActionLabel);
    }

    [Fact]
    public void A_server_that_cannot_be_reached_is_away_and_anything_else_keeps_its_own_words()
    {
        var away = DestinationTrouble.Of(Dropbox, new InvalidOperationException("dial tcp: lookup api.dropboxapi.com: no such host"), Other);
        Assert.Equal("«My Dropbox» can't be reached. Check this computer's connection.", away.Reason);
        Assert.True(away.Away);
        var unknown = DestinationTrouble.Of(Dropbox, new InvalidOperationException("Fatal: pack file damaged"), Other);
        Assert.Equal(("Something went wrong: Fatal: pack file damaged", TroubleAction.TryAgain, false), (unknown.Reason, unknown.Action, unknown.Away));
    }

    /// <summary>A restore into a network folder that went away: restic's line
    /// about that folder must not say the destination can't be reached.</summary>
    [Fact]
    public void What_a_failed_restore_says_about_the_folder_restored_into_is_not_the_destinations_fault()
    {
        const string target = @"\\nas\photos\back";
        var written = "{\"message_type\":\"error\",\"error\":{\"message\":\"open \\\\\\\\nas\\\\photos\\\\back\\\\a.jpg: The network path was not found.\"}}";
        Assert.Equal("The backup engine could not finish this restore.", Backspace.ViewModels.RestoreViewModel.WithoutLinesAbout("The backup engine could not finish this restore.\n" + written, target));
        const string read = "Load(<data/ab12>) failed: dial tcp: lookup api.dropboxapi.com: no such host";
        Assert.Equal(read, Backspace.ViewModels.RestoreViewModel.WithoutLinesAbout(written + "\n" + read, @"C:\elsewhere; " + target));
    }
}
