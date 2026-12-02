using System;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Backspace.Models;
using Backspace.Services;
using Backspace.Services.OAuth;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U292 decision 3 (owner, 2 December 2026, "all go"): a Dropbox or
/// Google destination knows its account; another account signed in is a new
/// place for the backups, the same account signed in again is not.</summary>
[Collection(Scenarios.ScenarioCollection.Name)]
public sealed class CloudAccountTests
{
    [Fact]
    public void The_providers_answers_give_the_account()
    {
        using var dropbox = JsonDocument.Parse("""{"account_id":"dbid:AAB","email":"a@example.com","name":{"display_name":"A"}}""");
        Assert.Equal(new CloudAccountIdentity.Account("dbid:AAB", "a@example.com"), CloudAccountIdentity.Parse(DestinationKind.DropboxAppScoped, dropbox.RootElement));
        using var google = JsonDocument.Parse("""{"user":{"permissionId":"0123","emailAddress":"b@example.com"}}""");
        Assert.Equal(new CloudAccountIdentity.Account("google:0123", "b@example.com"), CloudAccountIdentity.Parse(DestinationKind.GoogleDrive, google.RootElement));
        using var empty = JsonDocument.Parse("{}");
        Assert.Null(CloudAccountIdentity.Parse(DestinationKind.DropboxAppScoped, empty.RootElement));
        Assert.Null(CloudAccountIdentity.Parse(DestinationKind.GoogleDrive, empty.RootElement));
    }

    [Fact]
    public void Another_account_is_another_place_and_an_earlier_record_without_one_is_the_same()
    {
        using var workspace = new TempWorkspace();
        var before = new Destination { Kind = DestinationKind.DropboxAppScoped, PathOrSubpath = "Backups" };
        var mine = new Destination { Kind = DestinationKind.DropboxAppScoped, PathOrSubpath = "Backups", CloudAccountId = "dbid:A" };
        var theirs = new Destination { Kind = DestinationKind.DropboxAppScoped, PathOrSubpath = "Backups", CloudAccountId = "dbid:B" };
        Assert.NotEqual(ResticEngine.RepositorySetting(mine), ResticEngine.RepositorySetting(theirs));
        // Recorded before the account was known: the same place once it is.
        KnownRepositories.Remember("r1", new string('a', 64), "rclone:x:Backups", setting: ResticEngine.RepositorySetting(before));
        Assert.True(KnownRepositories.Knows("r1", "rclone:x:Backups", ResticEngine.RepositorySetting(mine)));
        // Recorded with account A: account B is not known there.
        KnownRepositories.Remember("r2", new string('b', 64), "rclone:x:Backups", setting: ResticEngine.RepositorySetting(mine));
        Assert.True(KnownRepositories.Knows("r2", "rclone:x:Backups", ResticEngine.RepositorySetting(mine)));
        Assert.False(KnownRepositories.Knows("r2", "rclone:x:Backups", ResticEngine.RepositorySetting(theirs)));
        // And not the other way round: a record with an account is not matched by a setting without one.
        Assert.False(KnownRepositories.Knows("r2", "rclone:x:Backups", ResticEngine.RepositorySetting(before)));
    }

    [AvaloniaFact]
    public async Task Signing_in_to_another_Google_account_says_what_happens_to_the_backups()
    {
        using var workspace = new TempWorkspace();
        var token = "{\"access_token\":\"x\",\"refresh_token\":\"y\",\"token_type\":\"Bearer\",\"scope\":\"" + CloudFolderAccess.GoogleScope + "\"}";
        var existing = new Destination { Name = "Google", Kind = DestinationKind.GoogleDrive, PathOrSubpath = "Backups", CloudAppFolderOnly = true,
            OAuthTokenRef = ServiceLocator.Secrets.PutNew("g", token), CloudAccountId = "google:111", CloudAccountEmail = "me@example.com" };
        var answer = new CloudAccountIdentity.Account("google:222", "other@example.com");
        CloudAccountIdentity.Override = (_, _, _) => Task.FromResult<CloudAccountIdentity.Account?>(answer);
        try
        {
            using var vm = new DestinationEditorViewModel(existing, false);
            vm.OAuthTokenInput = token;
            await vm.ValidateCommand.ExecuteAsync(null);
            Assert.Contains("This is another Google account (other@example.com) than the one this destination's backups are in (me@example.com).", vm.AuthStatus);
            Assert.Equal("google:222", vm.Working.CloudAccountId);
            // The same account signed in again: nothing to say.
            answer = new CloudAccountIdentity.Account("google:111", "me@example.com");
            await vm.ValidateCommand.ExecuteAsync(null);
            Assert.DoesNotContain("another Google account", vm.AuthStatus);
            // Not known (no network): the saved account stays.
            answer = null!;
            await vm.ValidateCommand.ExecuteAsync(null);
            Assert.Equal("google:111", vm.Working.CloudAccountId);
        }
        finally { CloudAccountIdentity.Override = null; }
    }
}
