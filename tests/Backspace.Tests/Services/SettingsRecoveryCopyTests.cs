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
/// U355 (owner, 9 December 2026): an encrypted copy of the settings kept with
/// the backups, opened on another computer with the saved-passwords password.
/// These pin the format's refusals (wrong password, changed name or date,
/// damaged or newer copies, no copy without a password) and the search in a
/// folder, which never opens a backup storage's own folders.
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

    private static byte[] Copy(byte[] vault, byte[] key, ComputerClaim.Claim? claim = null)
        => SettingsRecoveryCopy.Seal(vault, key, Config, claim ?? OldLaptop, "STUDY-PC", new DateTime(2026, 12, 9, 14, 2, 0, DateTimeKind.Utc), "1.6.0", 1);

    [Fact]
    public void The_password_opens_the_settings_the_saved_passwords_and_the_computer()
    {
        var (vault, key, id) = Vault("correct horse");
        var copy = Copy(vault, key);

        var peek = SettingsRecoveryCopy.Peek(copy);
        Assert.Equal("STUDY-PC", peek.Computer);
        Assert.Equal(id, peek.VaultId);
        Assert.Equal(1, peek.Backups);

        var opened = SettingsRecoveryCopy.Open(copy, "correct horse");
        Assert.NotNull(opened);
        Assert.Equal(Config, opened!.Contents.ConfigJson);
        Assert.Equal(OldLaptop, opened.Contents.Claim);
        Assert.Equal(vault, opened.VaultBytes);
        // The saved passwords come back as they were, the same password opening them.
        var parsed = VaultFile.Parse(opened.VaultBytes);
        Assert.Equal("repo-password", VaultFile.OpenBody(parsed, VaultFile.Unwrap(parsed, "correct horse")!)!["dest:1:storagepw"]);
        // Nothing readable without the password.
        Assert.DoesNotContain("Documents", Encoding.UTF8.GetString(copy));
        Assert.DoesNotContain("repo-password", Encoding.UTF8.GetString(copy));
    }

    [Fact]
    public void A_wrong_password_opens_nothing()
    {
        var (vault, key, _) = Vault("correct horse");
        Assert.Null(SettingsRecoveryCopy.Open(Copy(vault, key), "Correct horse"));
        Assert.Null(SettingsRecoveryCopy.Open(Copy(vault, key), ""));
    }

    [Fact]
    public void Saved_passwords_without_a_password_are_never_copied()
    {
        var (vault, key, _) = Vault("");
        Assert.Throws<InvalidOperationException>(() => Copy(vault, key));
    }

    [Fact]
    public void A_key_that_does_not_open_the_saved_passwords_writes_no_copy()
    {
        var (vault, _, _) = Vault("pw");
        Assert.Throws<InvalidOperationException>(() => Copy(vault, RandomNumberGenerator.GetBytes(32)));
    }

    [Fact]
    public void The_computer_name_or_date_shown_before_the_password_cannot_be_changed()
    {
        var (vault, key, _) = Vault("pw");
        var copy = Copy(vault, key);
        var at = Encoding.Latin1.GetString(copy).IndexOf("STUDY-PC", StringComparison.Ordinal);
        Assert.True(at > 0);
        var changed = (byte[])copy.Clone();
        Encoding.ASCII.GetBytes("ROBIN-PC").CopyTo(changed, at);
        Assert.Equal("ROBIN-PC", SettingsRecoveryCopy.Peek(changed).Computer);
        Assert.Null(SettingsRecoveryCopy.Open(changed, "pw"));

        var flipped = (byte[])copy.Clone();
        flipped[^1] ^= 1;
        Assert.Null(SettingsRecoveryCopy.Open(flipped, "pw"));
    }

    [Fact]
    public void A_damaged_or_newer_copy_says_so()
    {
        var (vault, key, _) = Vault("pw");
        var copy = Copy(vault, key);
        Assert.Throws<SettingsRecoveryCopy.DamagedException>(() => SettingsRecoveryCopy.Peek(copy[..20]));
        Assert.Throws<SettingsRecoveryCopy.DamagedException>(() => SettingsRecoveryCopy.Peek(Encoding.UTF8.GetBytes("not a copy at all")));
        var v = Encoding.Latin1.GetString(copy).IndexOf("{\"v\":1,", StringComparison.Ordinal);
        Assert.True(v > 0);
        var newer = (byte[])copy.Clone();
        newer[v + 5] = (byte)'9';
        var ex = Assert.Throws<SettingsRecoveryCopy.DamagedException>(() => SettingsRecoveryCopy.Peek(newer));
        Assert.Contains("newer version", ex.Message);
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
            var (vault, key, id) = Vault("pw");
            var copy = Copy(vault, key);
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
            new SettingsRecoveryCopy.Header { VaultId = vault, Computer = computer, SavedUtc = new DateTime(2026, 12, day, 0, 0, 0, DateTimeKind.Utc) });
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
