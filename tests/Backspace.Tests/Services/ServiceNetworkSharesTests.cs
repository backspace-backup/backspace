using System.Collections.Generic;
using System.IO;
using Backspace.Models;
using Backspace.Services;
using Backspace.Services.Platform.Windows;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// U071: the background service connects to a network share with the user
/// name and password saved for it, before each run, and disconnects after.
/// Windows' own connection call is replaced by a recording fake; the lab VM
/// checks the real one against an SMB share that refuses the service's
/// account without credentials.
/// </summary>
public sealed class ServiceNetworkSharesTests
{
    private sealed class FakeConnector : ServiceNetworkShares.INetworkConnector
    {
        public readonly Queue<int> Results = new();
        public readonly List<string> Calls = new();
        public int Connect(string root, string user, string password)
        {
            Calls.Add($"connect {root} {user} {password}");
            return Results.Count > 0 ? Results.Dequeue() : 0;
        }
        public void Disconnect(string root) => Calls.Add($"disconnect {root}");
    }

    private static (AppConfig Config, Backup Backup, Destination Share, SecretsStore Vault, TempWorkspace Ws) Setup(string path = @"\\nas\backups\pc")
    {
        var ws = new TempWorkspace();
        var vault = new SecretsStore();
        var share = new Destination { Name = "Home NAS", Kind = DestinationKind.NetworkShare, PathOrSubpath = path,
            NetworkUsername = "backup", NetworkPasswordRef = "dest:nas:netpw" };
        vault.Set("dest:nas:netpw", "s3cret");
        var local = new Destination { Name = "Disk", Kind = DestinationKind.LocalFolder, PathOrSubpath = @"D:\Backups" };
        var backup = new Backup { Name = "Photos" };
        backup.Targets.Add(new BackupTarget { DestinationId = share.Id });
        backup.Targets.Add(new BackupTarget { DestinationId = local.Id });
        var config = new AppConfig(); config.Destinations.Add(share); config.Destinations.Add(local); config.Backups.Add(backup);
        return (config, backup, share, vault, ws);
    }

    [Theory]
    [InlineData(@"\\nas\backups\pc\photos", @"\\nas\backups")]
    [InlineData(@"\\nas\backups", @"\\nas\backups")]
    [InlineData(@"\\nas", null)]
    [InlineData(@"Z:\backups", null)]
    [InlineData(@"\\?\C:\backups", null)]
    [InlineData(@"\\.\pipe\x", null)]
    [InlineData("", null)]
    public void The_share_of_a_network_path(string path, string? root)
        => Assert.Equal(root, NetworkSharePath.ShareRoot(path));

    [Fact]
    public void Connects_once_per_share_with_the_saved_credentials_and_disconnects_after()
    {
        var (config, backup, share, vault, ws) = Setup();
        using var _ = ws;
        // A second destination on the same share is connected only once.
        var second = new Destination { Name = "NAS 2", Kind = DestinationKind.NetworkShare, PathOrSubpath = @"\\NAS\Backups\other",
            NetworkUsername = "backup", NetworkPasswordRef = "dest:nas:netpw" };
        config.Destinations.Add(second); backup.Targets.Add(new BackupTarget { DestinationId = second.Id });
        var fake = new FakeConnector();
        using (ServiceNetworkShares.Connect(backup, config, vault, fake))
            Assert.Equal(new[] { @"connect \\nas\backups backup s3cret" }, fake.Calls);
        Assert.Equal(new[] { @"connect \\nas\backups backup s3cret", @"disconnect \\nas\backups" }, fake.Calls);
    }

    [Fact]
    public void A_refused_password_explains_itself_and_leaves_nothing_connected()
    {
        var (config, backup, _, vault, ws) = Setup();
        using var _ = ws;
        var fake = new FakeConnector(); fake.Results.Enqueue(1326);
        using (var shares = ServiceNetworkShares.Connect(backup, config, vault, fake))
        {
            var ex = Assert.Throws<ShareConnectionException>(shares.Require);
            Assert.Contains("«Home NAS»", ex.Message);
            Assert.Contains("refused the user name or password", ex.Message);
            Assert.DoesNotContain("s3cret", ex.Message);
        }
        Assert.Equal(new[] { @"connect \\nas\backups backup s3cret" }, fake.Calls);
    }

    [Fact]
    public void An_unreachable_share_says_to_check_the_device_and_is_used_once_it_is_back()
    {
        var (config, backup, share, vault, ws) = Setup();
        using var _ = ws;
        var fake = new FakeConnector(); fake.Results.Enqueue(53); fake.Results.Enqueue(53);
        using (var shares = ServiceNetworkShares.Connect(backup, config, vault, fake))
        {
            // Asked when its turn comes: still off, then back.
            var problem = shares.ProblemOf(share);
            Assert.True(problem!.Offline);
            Assert.Contains("cannot be reached", problem.Message);
            Assert.Null(shares.ProblemOf(share));
            Assert.Null(shares.ProblemOf(share)); // connected: not asked again
            Assert.Equal(3, fake.Calls.Count);
        }
        Assert.Equal(@"disconnect \\nas\backups", fake.Calls[^1]);
    }

    /// <summary>A share that doesn't exist, or a refused password, never
    /// comes back by itself: a failure, not a wait.</summary>
    [Theory]
    [InlineData(67, false)]
    [InlineData(1326, false)]
    [InlineData(9999, false)]
    [InlineData(64, true)]
    [InlineData(1231, true)]
    public void Only_a_device_that_does_not_answer_is_waited_for(int code, bool waits)
    {
        var (config, backup, share, vault, ws) = Setup();
        using var _ = ws;
        var fake = new FakeConnector(); fake.Results.Enqueue(code); fake.Results.Enqueue(code);
        using var shares = ServiceNetworkShares.Connect(backup, config, vault, fake);
        Assert.Equal(waits, shares.ProblemOf(share)!.Offline);
    }

    /// <summary>U438: the service's runs share one connection per share in
    /// Windows, and the run that ended first closed it under the others.</summary>
    [Fact]
    public void A_share_another_run_still_uses_stays_connected()
    {
        var (config, backup, _, vault, ws) = Setup(@"\\u438-" + System.Guid.NewGuid().ToString("N")[..8] + @"\backups\pc");
        using var _ = ws;
        var first = new FakeConnector();
        var second = new FakeConnector();
        // The second run finds it connected with another user name: it is not taken from the first.
        second.Results.Enqueue(ServiceNetworkShares.ErrorSessionCredentialConflict);
        var one = ServiceNetworkShares.Connect(backup, config, vault, first);
        var two = ServiceNetworkShares.Connect(backup, config, vault, second);
        two.Require();
        Assert.DoesNotContain(second.Calls, c => c.StartsWith("disconnect"));
        one.Dispose();
        Assert.DoesNotContain(first.Calls, c => c.StartsWith("disconnect"));
        two.Dispose();
        Assert.StartsWith("disconnect", second.Calls[^1]);
    }

    [Fact]
    public void Listing_one_destination_leaves_the_other_shares_alone()
    {
        var (config, backup, share, vault, ws) = Setup();
        using var _ = ws;
        var fake = new FakeConnector();
        using (ServiceNetworkShares.Connect(backup, config, vault, fake, destinationId: backup.Targets[1].DestinationId)) { }
        Assert.Empty(fake.Calls);
        using (ServiceNetworkShares.Connect(backup, config, vault, fake, destinationId: share.Id)) { }
        Assert.Equal(2, fake.Calls.Count);
    }

    [Fact]
    public void An_earlier_connection_with_other_credentials_is_replaced()
    {
        var (config, backup, _, vault, ws) = Setup();
        using var _ = ws;
        var fake = new FakeConnector(); fake.Results.Enqueue(ServiceNetworkShares.ErrorSessionCredentialConflict); fake.Results.Enqueue(0);
        using (ServiceNetworkShares.Connect(backup, config, vault, fake)) { }
        Assert.Equal(new[] { @"connect \\nas\backups backup s3cret", @"disconnect \\nas\backups",
            @"connect \\nas\backups backup s3cret", @"disconnect \\nas\backups" }, fake.Calls);
    }

    [Fact]
    public void A_failure_on_the_second_share_leaves_the_first_usable()
    {
        var (config, backup, _, vault, ws) = Setup();
        using var _ = ws;
        var other = new Destination { Name = "Office", Kind = DestinationKind.NetworkShare, PathOrSubpath = @"\\office\backups",
            NetworkUsername = "backup", NetworkPasswordRef = "dest:nas:netpw" };
        config.Destinations.Add(other); backup.Targets.Add(new BackupTarget { DestinationId = other.Id });
        var fake = new FakeConnector(); fake.Results.Enqueue(0); fake.Results.Enqueue(1326);
        using (var shares = ServiceNetworkShares.Connect(backup, config, vault, fake))
        {
            Assert.Null(shares.ProblemOf(config.Destinations[0]));
            Assert.DoesNotContain(fake.Calls, c => c.StartsWith("disconnect"));
        }
        Assert.Equal(@"disconnect \\nas\backups", fake.Calls[^1]);
    }

    [Fact]
    public void A_missing_password_is_refused_before_any_connection()
    {
        var (config, backup, share, vault, ws) = Setup();
        using var _ = ws;
        vault.Remove(share.NetworkPasswordRef!);
        var fake = new FakeConnector();
        var ex = Assert.Throws<ShareConnectionException>(ServiceNetworkShares.Connect(backup, config, vault, fake).Require);
        Assert.Equal("The background service signs in to the network share «Home NAS» with its own user name and password, and none are saved. Edit the destination and enter them.", ex.Message);
        Assert.Empty(fake.Calls);
    }

    /// <summary>U171: with the service set up it runs every backup, so a share
    /// saved without its user name (it used to stay with the window) fails the
    /// run with what to enter, before any connection or engine start.</summary>
    [Fact]
    public void A_share_saved_without_a_user_name_fails_saying_what_to_enter()
    {
        var (config, backup, share, vault, ws) = Setup();
        using var _ = ws;
        share.NetworkUsername = null;
        var fake = new FakeConnector();
        var ex = Assert.Throws<ShareConnectionException>(ServiceNetworkShares.Connect(backup, config, vault, fake).Require);
        Assert.Contains("«Home NAS»", ex.Message);
        Assert.Contains("enter them", ex.Message);
        Assert.Empty(fake.Calls);
    }

    /// <summary>U171: a drive letter exists only in the owner's sign-in. It
    /// used to be skipped here, leaving the engine to fail on a missing Z:.</summary>
    [Fact]
    public void A_share_saved_as_a_drive_letter_fails_asking_for_its_network_path()
    {
        var (config, backup, _, vault, ws) = Setup(@"Z:\backups\pc");
        using var _ = ws;
        var fake = new FakeConnector();
        var ex = Assert.Throws<ShareConnectionException>(ServiceNetworkShares.Connect(backup, config, vault, fake).Require);
        Assert.Contains(@"Z:\backups\pc", ex.Message);
        Assert.Contains(@"enter its network path, like \\server\share\folder", ex.Message);
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public void A_backup_without_network_shares_connects_nothing()
    {
        var (config, backup, share, vault, ws) = Setup();
        using var _ = ws;
        backup.Targets.RemoveAll(t => t.DestinationId == share.Id);
        var fake = new FakeConnector();
        using (ServiceNetworkShares.Connect(backup, config, vault, fake)) { }
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public void A_path_that_is_not_a_mapped_drive_is_kept()
    {
        Assert.Equal(@"\\nas\backups\pc", ServiceNetworkShares.ToNetworkPath(@"\\nas\backups\pc"));
        Assert.Equal(System.Environment.SystemDirectory, ServiceNetworkShares.ToNetworkPath(System.Environment.SystemDirectory));
    }
}
