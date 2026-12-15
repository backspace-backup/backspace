using System.Text.Json;
using Backspace.Models;
using Backspace.Services.OAuth;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// U404 (Dropbox's notice of December 2026): several Dropbox accounts may share
/// one email address, so an app must tell accounts apart by account_id, never
/// by email. Backspace keeps the account_id of the account a destination's
/// backups are in, and compares only that; the email is shown, never compared.
/// </summary>
public class DropboxAccountIdTests
{
    [Fact]
    public void The_account_is_its_account_id()
    {
        using var body = JsonDocument.Parse("""{"account_id":"dbid:AAA","email":"same@example.com","name":{"display_name":"Work"}}""");
        Assert.Equal(new CloudAccountIdentity.Account("dbid:AAA", "same@example.com"), CloudAccountIdentity.Parse(DestinationKind.DropboxAppScoped, body.RootElement));
        // No account_id: unknown, never the email instead.
        using var noId = JsonDocument.Parse("""{"email":"same@example.com"}""");
        Assert.Null(CloudAccountIdentity.Parse(DestinationKind.DropboxAppScoped, noId.RootElement));
    }

    [Fact]
    public void Two_accounts_with_one_email_are_two_accounts()
    {
        var other = new CloudAccountIdentity.Account("dbid:BBB", "same@example.com");
        var notice = DestinationEditorViewModel.OtherAccountNotice(DestinationKind.DropboxAppScoped, "dbid:AAA", "same@example.com", other);
        Assert.Equal("This is another Dropbox account than the one this destination's backups are in. Once you save, backups start afresh in this account's folder; the earlier backups stay in the other account, and Restore shows this account's backups.", notice);
    }

    [Fact]
    public void The_same_account_with_a_new_email_is_the_same_account()
    {
        var renamed = new CloudAccountIdentity.Account("dbid:AAA", "new@example.com");
        Assert.Null(DestinationEditorViewModel.OtherAccountNotice(DestinationKind.DropboxAppScoped, "dbid:AAA", "old@example.com", renamed));
        // Different accounts with different emails still name both.
        var other = new CloudAccountIdentity.Account("dbid:BBB", "b@example.com");
        Assert.Contains("(b@example.com)", DestinationEditorViewModel.OtherAccountNotice(DestinationKind.DropboxAppScoped, "dbid:AAA", "a@example.com", other));
    }
}
