using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// U355 (owner, 9 and 10 December 2026): a copy of the settings kept with
/// the backups, locked the way those backups are, so no password is asked
/// that the person doesn't already need. These pin: no password for backups
/// without one, the backups' password otherwise (a wrong one opens nothing),
/// the saved passwords riding along only sealed with their own password,
/// changed or damaged copies refused, and the search in a folder, which
/// never opens a backup storage's own folders.
/// </summary>
public sealed class SettingsRecoveryCopyTests
{
    internal static (byte[] Vault, byte[] Key, string Id) Vault(string password, string secret = "repo-password")
    {
        var id = VaultFile.NewId();
        var key = RandomNumberGenerator.GetBytes(VaultFile.KeyBytes);
        var vault = VaultFile.Compose(VaultFile.NewHeader(id, key, password),
            VaultFile.SealBody(id, key, new Dictionary<string, string> { ["dest:1:storagepw"] = secret }));
        return (vault, key, id);
    }

    private const string Config = "{\"backups\":[{\"name\":\"Documents\"}],\"destinations\":[{\"name\":\"Google Drive\"}]}";
    private static readonly ComputerClaim.Claim OldLaptop = new("a1b2c3", "STUDY-PC", new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc));
    private static readonly string SettingsId = VaultFile.NewId();

    internal static SettingsRecoveryCopy.Source Source(string settingsId, ComputerClaim.Claim? claim, string config = Config, string computer = "STUDY-PC")
        => new(settingsId, "dest-1", config, claim, computer, new DateTime(2026, 12, 9, 14, 2, 0, DateTimeKind.Utc), "1.6.1", 1);

    private static byte[] Copy(SettingsRecoveryCopy.Lock seal, byte[]? vault = null, ComputerClaim.Claim? claim = null)
        => SettingsRecoveryCopy.Seal(Source(SettingsId, claim ?? OldLaptop), seal, vault);

    [Fact]
    public void Backups_without_a_password_give_a_copy_that_opens_without_one()
    {
        var copy = Copy(SettingsRecoveryCopy.Lock.None(SettingsId));
        var peek = SettingsRecoveryCopy.Peek(copy);
        Assert.Equal("STUDY-PC", peek.Computer);
        Assert.Equal(SettingsId, peek.SettingsId);
        Assert.Equal("dest-1", peek.DestinationId);
        Assert.False(peek.NeedsBackupsPassword);
        Assert.False(peek.HasSavedPasswords);

        var opened = SettingsRecoveryCopy.Open(copy, null);
        Assert.NotNull(opened);
        Assert.Equal(Config, opened!.Contents.ConfigJson);
        Assert.Equal(OldLaptop, opened.Contents.Claim);
        Assert.Null(opened.VaultBytes);
        Assert.Null(opened.BackupsPassword);
        // Any password typed changes nothing.
        Assert.NotNull(SettingsRecoveryCopy.Open(copy, "anything"));
    }

    [Fact]
    public void Backups_with_a_password_give_a_copy_locked_with_that_same_password()
    {
        var copy = Copy(SettingsRecoveryCopy.Lock.WithPassword("my backups' password"));
        Assert.True(SettingsRecoveryCopy.Peek(copy).NeedsBackupsPassword);
        var opened = SettingsRecoveryCopy.Open(copy, "my backups' password");
        Assert.NotNull(opened);
        Assert.Equal(Config, opened!.Contents.ConfigJson);
        Assert.Equal("my backups' password", opened.BackupsPassword);
        // Nothing readable without it, and a wrong or missing one opens nothing.
        Assert.DoesNotContain("Documents", Encoding.UTF8.GetString(copy));
        Assert.Null(SettingsRecoveryCopy.Open(copy, "My backups' password"));
        Assert.Null(SettingsRecoveryCopy.Open(copy, ""));
        Assert.Null(SettingsRecoveryCopy.Open(copy, null));
    }

    [Fact]
    public void The_next_copy_keeps_the_lock_of_the_one_before()
    {
        var first = Copy(SettingsRecoveryCopy.Lock.WithPassword("pw"));
        var kept = SettingsRecoveryCopy.LockOf(first, "pw")!;
        Assert.Equal(SettingsRecoveryCopy.Peek(first).Salt, kept.Salt);
        var next = Copy(kept);
        Assert.NotNull(SettingsRecoveryCopy.Open(next, "pw"));
        Assert.NotNull(SettingsRecoveryCopy.OpenWith(next, kept));
        // A lock from another password doesn't open it.
        Assert.Null(SettingsRecoveryCopy.OpenWith(next, SettingsRecoveryCopy.LockOf(first, "other")!));
        Assert.Null(SettingsRecoveryCopy.LockOf(Copy(SettingsRecoveryCopy.Lock.None(SettingsId)), "pw"));
    }

    [Fact]
    public void Saved_passwords_ride_along_sealed_with_their_own_password_only()
    {
        var (vault, _, _) = Vault("vault password");
        var copy = Copy(SettingsRecoveryCopy.Lock.None(SettingsId), vault);
        Assert.True(SettingsRecoveryCopy.Peek(copy).HasSavedPasswords);
        var opened = SettingsRecoveryCopy.Open(copy, null)!;
        Assert.Equal(vault, opened.VaultBytes);
        Assert.DoesNotContain("repo-password", Encoding.UTF8.GetString(copy));
        // Only their own password opens them.
        Assert.False(SettingsRecovery.OpensSavedPasswords(opened, "wrong"));
        Assert.False(SettingsRecovery.OpensSavedPasswords(opened, ""));
        Assert.True(SettingsRecovery.OpensSavedPasswords(opened, "vault password"));
        var parsed = VaultFile.Parse(opened.VaultBytes!);
        Assert.Equal("repo-password", VaultFile.OpenBody(parsed, VaultFile.Unwrap(parsed, "vault password")!)!["dest:1:storagepw"]);
        // Saved passwords without a password of their own are never copied.
        var (open, _, _) = Vault("");
        Assert.Throws<InvalidOperationException>(() => Copy(SettingsRecoveryCopy.Lock.None(SettingsId), open));
    }

    [Fact]
    public void The_computer_name_or_date_shown_first_cannot_be_changed_unnoticed()
    {
        foreach (var seal in new[] { SettingsRecoveryCopy.Lock.None(SettingsId), SettingsRecoveryCopy.Lock.WithPassword("pw") })
        {
            var copy = Copy(seal);
            var at = Encoding.Latin1.GetString(copy).IndexOf("STUDY-PC", StringComparison.Ordinal);
            Assert.True(at > 0);
            var changed = (byte[])copy.Clone();
            Encoding.ASCII.GetBytes("ROBIN-PC").CopyTo(changed, at);
            Assert.Equal("ROBIN-PC", SettingsRecoveryCopy.Peek(changed).Computer);
            var flipped = (byte[])copy.Clone();
            flipped[^1] ^= 1;
            if (seal.Kind == SettingsRecoveryCopy.LockNone)
            {
                Assert.Throws<SettingsRecoveryCopy.DamagedException>(() => SettingsRecoveryCopy.Open(changed, null));
                Assert.Throws<SettingsRecoveryCopy.DamagedException>(() => SettingsRecoveryCopy.Open(flipped, null));
            }
            else
            {
                Assert.Null(SettingsRecoveryCopy.Open(changed, "pw"));
                Assert.Null(SettingsRecoveryCopy.Open(flipped, "pw"));
            }
        }
    }

    [Fact]
    public void Swapping_the_saved_passwords_inside_a_copy_is_noticed()
    {
        var (vault, _, _) = Vault("pw");
        var copy = Copy(SettingsRecoveryCopy.Lock.None(SettingsId), vault);
        var at = Encoding.Latin1.GetString(copy).IndexOf(Encoding.Latin1.GetString(vault), StringComparison.Ordinal);
        Assert.True(at > 0);
        // A byte of the saved passwords' sealed part changed: the copy no longer opens.
        var swapped = (byte[])copy.Clone();
        swapped[at + vault.Length - 1] ^= 1;
        Assert.Throws<SettingsRecoveryCopy.DamagedException>(() => SettingsRecoveryCopy.Open(swapped, null));
    }

    [Fact]
    public void A_damaged_older_or_newer_copy_says_so()
    {
        var copy = Copy(SettingsRecoveryCopy.Lock.None(SettingsId));
        Assert.Throws<SettingsRecoveryCopy.DamagedException>(() => SettingsRecoveryCopy.Peek(copy[..20]));
        Assert.Throws<SettingsRecoveryCopy.DamagedException>(() => SettingsRecoveryCopy.Peek(Encoding.UTF8.GetBytes("not a copy at all")));
        var v = Encoding.Latin1.GetString(copy).IndexOf("{\"v\":2,", StringComparison.Ordinal);
        Assert.True(v > 0);
        var newer = (byte[])copy.Clone();
        newer[v + 5] = (byte)'9';
        Assert.Contains("newer version", Assert.Throws<SettingsRecoveryCopy.DamagedException>(() => SettingsRecoveryCopy.Peek(newer)).Message);
        var newerFormat = (byte[])copy.Clone();
        newerFormat[7] = (byte)'3';
        Assert.Contains("newer version", Assert.Throws<SettingsRecoveryCopy.DamagedException>(() => SettingsRecoveryCopy.Peek(newerFormat)).Message);
    }

    [Fact]
    public void The_settings_id_is_made_once_and_put_back_with_recovered_settings()
    {
        var root = Directory.CreateTempSubdirectory("backspace-u355-id-").FullName;
        try
        {
            var id = SettingsRecoveryCopy.SettingsId(root);
            Assert.True(VaultFile.IsId(id));
            Assert.Equal(id, SettingsRecoveryCopy.SettingsId(root));
            var recovered = VaultFile.NewId();
            SettingsRecoveryCopy.SetSettingsId(recovered, root);
            Assert.Equal(recovered, SettingsRecoveryCopy.SettingsId(root));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Each_set_of_settings_has_its_own_file_name()
    {
        var a = VaultFile.NewId();
        var b = VaultFile.NewId();
        Assert.NotEqual(SettingsRecoveryCopy.FileNameFor(a), SettingsRecoveryCopy.FileNameFor(b));
        Assert.True(SettingsRecoveryCopy.IsCopyName(SettingsRecoveryCopy.FileNameFor(a)));
        Assert.False(SettingsRecoveryCopy.IsCopyName("backspace-settings-.bin"));
        Assert.False(SettingsRecoveryCopy.IsCopyName("config"));
    }

    [Fact]
    public async Task A_folder_search_finds_copies_beside_backup_storages_and_never_inside_them()
    {
        var root = Directory.CreateTempSubdirectory("backspace-u355-").FullName;
        try
        {
            var id = SettingsId;
            var copy = Copy(SettingsRecoveryCopy.Lock.None(SettingsId));
            // M:\Backup\Backspace\local_dropbox: a storage two folders down.
            var storage = Directory.CreateDirectory(Path.Combine(root, "Backup", "Backspace", "local_dropbox")).FullName;
            File.WriteAllText(Path.Combine(storage, "config"), "restic");
            var data = Directory.CreateDirectory(Path.Combine(storage, "data", "00")).FullName;
            File.WriteAllBytes(Path.Combine(storage, SettingsRecoveryCopy.FileNameFor(id)), copy);
            // A stray file of the same name inside the storage's data is not a copy.
            File.WriteAllBytes(Path.Combine(data, SettingsRecoveryCopy.FileNameFor(VaultFile.NewId())), copy);

            var place = new SettingsRecoveryPlace("drive", Folder: root);
            var found = await SettingsRecoveryStorage.FindAsync(place, default);
            Assert.Equal(["Backup/Backspace/local_dropbox/" + SettingsRecoveryCopy.FileNameFor(id)], found);

            var listed = await SettingsRecovery.FindAsync(place, default);
            Assert.Equal("STUDY-PC", Assert.Single(listed).Header.Computer);

            // The same through rclone, as a cloud storage is searched; and one
            // kept in a folder called "data" is found too (U463: it was skipped).
            var named = Directory.CreateDirectory(Path.Combine(root, "data", "study")).FullName;
            File.WriteAllBytes(Path.Combine(named, SettingsRecoveryCopy.FileNameFor(id)), copy);
            var cloud = await SettingsRecoveryStorage.FindAsync(new SettingsRecoveryPlace("cloud", RcloneTarget: root), default, maxDepth: 6);
            Assert.Equal(["Backup/Backspace/local_dropbox/" + SettingsRecoveryCopy.FileNameFor(id), "data/study/" + SettingsRecoveryCopy.FileNameFor(id)], cloud.Order(StringComparer.Ordinal));

            Directory.Delete(Path.Combine(root, "data"), recursive: true);

            // Too deep: not searched.
            Assert.Empty(await SettingsRecoveryStorage.FindAsync(place, default, maxDepth: 2));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Writing_a_copy_replaces_the_previous_one_whole()
    {
        var root = Directory.CreateTempSubdirectory("backspace-u355-").FullName;
        try
        {
            var place = new SettingsRecoveryPlace("drive", Folder: root);
            await SettingsRecoveryStorage.WriteAsync(place, "backspace-settings-0123456789ab.bin", [1, 2, 3], default);
            await SettingsRecoveryStorage.WriteAsync(place, "backspace-settings-0123456789ab.bin", [4, 5], default);
            Assert.Equal([4, 5], await SettingsRecoveryStorage.ReadAsync(place, "backspace-settings-0123456789ab.bin", default));
            Assert.Null(await SettingsRecoveryStorage.ReadAsync(place, "backspace-settings-ba9876543210.bin", default));
            Assert.Single(Directory.GetFiles(root)); // No temporary file left.
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Copies_of_the_same_settings_are_listed_once_newest_first()
    {
        SettingsRecovery.Found F(string vault, int day, string computer) => new(new SettingsRecoveryPlace("x", Folder: "x"), computer + day, [],
            new SettingsRecoveryCopy.Header { SettingsId = vault, Computer = computer, SavedUtc = new DateTime(2026, 12, day, 0, 0, 0, DateTimeKind.Utc) });
        var list = SettingsRecovery.Newest([F("a", 1, "STUDY-PC"), F("b", 5, "ROBIN-PC"), F("a", 7, "STUDY-PC")]);
        Assert.Equal(["STUDY-PC7", "ROBIN-PC5"], list.Select(f => f.RelativePath));
    }

    [Fact]
    public void The_S3_place_gives_rclone_the_connection_without_a_configuration_file()
    {
        var place = SettingsRecoveryStorage.S3("S3", "s3.eu-central-1.amazonaws.com", "eu-central-1", "my-bucket", "/backups/", "AK", "SK");
        Assert.Equal(":s3:my-bucket/backups", place.RcloneTarget);
        Assert.Equal(":s3:my-bucket/backups/backspace-settings-0123456789ab.bin", place.Child("backspace-settings-0123456789ab.bin"));
        Assert.Equal("https://s3.eu-central-1.amazonaws.com", place.Environment!["RCLONE_S3_ENDPOINT"]);
        Assert.Equal(SettingsRecoveryStorage.NoConfigFile, place.Environment["RCLONE_CONFIG"]);
        Assert.Equal("gdrive-1234:x.bin", new SettingsRecoveryPlace("g", RcloneTarget: "gdrive-1234:").Child("x.bin"));
    }
}
