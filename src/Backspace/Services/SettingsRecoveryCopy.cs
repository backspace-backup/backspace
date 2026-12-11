using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Backspace.Services;

/// <summary>
/// A copy of Backspace's settings kept with the backups themselves (U355,
/// owner, 9 and 10 December 2026): after a stolen computer, a reinstalled
/// system or on a borrowed laptop, signing in to the place the backups are
/// brings back every backup and destination, without the Backspace folder.
///
/// <para>The copy is locked the way the backups beside it are, so it never
/// asks for a password the person doesn't already need: backups without a
/// password give a copy without one (as readable as the backups themselves),
/// and backups with a password give a copy locked with that same password.
/// The saved-passwords password is never needed. When the saved passwords
/// have a password of their own, they ride along as they are on disk, still
/// sealed with it: typing it is optional and brings back the other sign-ins
/// and passwords too.</para>
///
/// <para>One file per set of settings at the root of each destination's
/// backup storage, <c>backspace-settings-&lt;id&gt;.bin</c>. Layout: the
/// 8-byte marker <c>BSRECOV2</c>, a 4-byte little-endian header length, a
/// UTF-8 JSON header (computer name, date, version, how it is locked: shown
/// before any password is typed), a 4-byte length and the saved-passwords
/// file (length 0 when not included), then a 12-byte nonce, a 16-byte tag
/// and the AES-256-GCM ciphertext of the settings. The key comes from the
/// backups' password (PBKDF2-SHA256, its salt in the header), or, for backups
/// without one, from the copy's id: that only detects damage and changes.
/// The header and the saved-passwords file are authenticated with the
/// settings, so a name or date can't be swapped unnoticed.</para>
/// </summary>
internal static class SettingsRecoveryCopy
{
    internal const int FormatVersion = 2;
    private const int NonceBytes = 12, TagBytes = 16, SaltBytes = 16, MaxHeaderBytes = 64 * 1024, MaxVaultBytes = 16 * 1024 * 1024;
    private static readonly byte[] Marker = "BSRECOV2"u8.ToArray();
    private static readonly Regex NamePattern = new(@"^backspace-settings-[0-9a-f]{12}\.bin$", RegexOptions.CultureInvariant);

    /// <summary>How a copy is locked: like the backups beside it.</summary>
    internal const string LockNone = "none", LockBackupsPassword = "backups-password";

    /// <summary>The copy's name: one per set of settings, so two computers
    /// with their own settings never replace each other's copy.</summary>
    internal static string FileNameFor(string settingsId) => "backspace-settings-" + settingsId[..12] + ".bin";
    internal static bool IsCopyName(string name) => NamePattern.IsMatch(name);
    /// <summary>For listing: every copy, whatever its settings.</summary>
    internal const string FilePattern = "backspace-settings-*.bin";

    internal sealed class Header
    {
        [JsonPropertyName("v")] public int V { get; set; }
        [JsonPropertyName("id")] public string SettingsId { get; set; } = "";
        [JsonPropertyName("computer")] public string Computer { get; set; } = "";
        [JsonPropertyName("saved")] public DateTime SavedUtc { get; set; }
        [JsonPropertyName("version")] public string AppVersion { get; set; } = "";
        [JsonPropertyName("backups")] public int Backups { get; set; }
        /// <summary>The destination this copy sits at, in its settings.</summary>
        [JsonPropertyName("destination")] public string DestinationId { get; set; } = "";
        [JsonPropertyName("lock")] public string Lock { get; set; } = LockNone;
        [JsonPropertyName("iter")] public int Iterations { get; set; }
        [JsonPropertyName("salt")] public string Salt { get; set; } = "";
        /// <summary>The saved passwords are included, sealed with their own password.</summary>
        [JsonPropertyName("savedPasswords")] public bool HasSavedPasswords { get; set; }

        [JsonIgnore] internal bool NeedsBackupsPassword => Lock == LockBackupsPassword;
    }

    internal sealed class Contents
    {
        [JsonPropertyName("config")] public string ConfigJson { get; set; } = "";
        [JsonPropertyName("claim")] public ComputerClaim.Claim? Claim { get; set; }
    }

    /// <summary>An opened copy: what it holds, the saved-passwords file when
    /// included (null otherwise), and the backups' password that opened it.</summary>
    internal sealed record Opened(Header Header, byte[]? VaultBytes, Contents Contents, string? BackupsPassword);

    internal sealed class DamagedException(string message) : IOException(message);

    private sealed record Parts(Header Header, byte[] HeaderBytes, byte[]? VaultBytes, byte[] Sealed);

    /// <summary>What a copy is made from.</summary>
    internal sealed record Source(string SettingsId, string DestinationId, string ConfigJson, ComputerClaim.Claim? Claim,
        string Computer, DateTime SavedUtc, string AppVersion, int Backups);

    /// <summary>A key for a copy, kept to write the next copy without
    /// deriving it again.</summary>
    internal sealed record Lock(string Kind, int Iterations, string Salt, byte[] Key)
    {
        /// <summary>The lock for backups without a password.</summary>
        internal static Lock None(string settingsId) => new(LockNone, 0, "", OpenKey(settingsId));

        /// <summary>A new lock for backups with a password.</summary>
        internal static Lock WithPassword(string password)
        {
            var salt = RandomNumberGenerator.GetBytes(SaltBytes);
            return new Lock(LockBackupsPassword, VaultFile.Iterations, Convert.ToBase64String(salt),
                VaultFile.DeriveKek(password, salt, VaultFile.Iterations));
        }
    }

    /// <summary>The key of a copy without a password: from its id, which
    /// anyone can read. It only tells damage and changes apart.</summary>
    private static byte[] OpenKey(string settingsId) => SHA256.HashData(Encoding.UTF8.GetBytes("backspace-settings-copy:" + settingsId));

    /// <summary>A new copy. <paramref name="vaultBytes"/>: the saved-passwords
    /// file when it has a password of its own, otherwise null.</summary>
    internal static byte[] Seal(Source source, Lock seal, byte[]? vaultBytes)
    {
        if (vaultBytes is not null && VaultFile.Parse(vaultBytes).Header.NoPassword)
            throw new InvalidOperationException("Saved passwords without a password are never copied to a destination.");
        var header = JsonSerializer.SerializeToUtf8Bytes(new Header
        {
            V = FormatVersion, SettingsId = source.SettingsId, Computer = source.Computer, SavedUtc = source.SavedUtc,
            AppVersion = source.AppVersion, Backups = source.Backups, DestinationId = source.DestinationId,
            Lock = seal.Kind, Iterations = seal.Iterations, Salt = seal.Salt, HasSavedPasswords = vaultBytes is not null,
        });
        var vault = vaultBytes ?? [];
        var clear = JsonSerializer.SerializeToUtf8Bytes(new Contents { ConfigJson = source.ConfigJson, Claim = source.Claim });
        try
        {
            var output = new byte[Marker.Length + 4 + header.Length + 4 + vault.Length + NonceBytes + TagBytes + clear.Length];
            var at = 0;
            Marker.CopyTo(output, at); at += Marker.Length;
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(at, 4), header.Length); at += 4;
            header.CopyTo(output, at); at += header.Length;
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(at, 4), vault.Length); at += 4;
            vault.CopyTo(output, at); at += vault.Length;
            var nonce = output.AsSpan(at, NonceBytes);
            RandomNumberGenerator.Fill(nonce);
            using var gcm = new AesGcm(seal.Key, TagBytes);
            gcm.Encrypt(nonce, clear, output.AsSpan(at + NonceBytes + TagBytes), output.AsSpan(at + NonceBytes, TagBytes),
                Aad(header, vault));
            return output;
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    /// <summary>What a copy says about itself, readable without a password.</summary>
    internal static Header Peek(byte[] bytes) => Split(bytes).Header;

    /// <summary>The copy's settings, or null when the password doesn't open
    /// them. A copy without a password opens with any (or none).</summary>
    internal static Opened? Open(byte[] bytes, string? backupsPassword)
    {
        var parts = Split(bytes);
        if (!parts.Header.NeedsBackupsPassword) return Decrypt(parts, OpenKey(parts.Header.SettingsId), null);
        if (string.IsNullOrEmpty(backupsPassword)) return null;
        var key = KeyFor(parts.Header, backupsPassword);
        try { return Decrypt(parts, key, backupsPassword); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    /// <summary>With a key already derived (<see cref="LockOf"/>): the copy
    /// this computer wrote before. Null when it doesn't open.</summary>
    internal static Opened? OpenWith(byte[] bytes, Lock seal)
    {
        var parts = Split(bytes);
        var key = parts.Header.NeedsBackupsPassword ? seal.Key : OpenKey(parts.Header.SettingsId);
        return Decrypt(parts, key, null);
    }

    /// <summary>The lock an existing copy was made with, from the backups'
    /// password, so the next copy keeps its salt; null when the copy isn't
    /// locked with a password.</summary>
    internal static Lock? LockOf(byte[] bytes, string backupsPassword)
    {
        var header = Split(bytes).Header;
        if (!header.NeedsBackupsPassword) return null;
        return new Lock(LockBackupsPassword, header.Iterations, header.Salt, KeyFor(header, backupsPassword));
    }

    private static byte[] KeyFor(Header header, string password)
        => VaultFile.DeriveKek(password, Convert.FromBase64String(header.Salt), header.Iterations);

    private static Opened? Decrypt(Parts parts, byte[] key, string? password)
    {
        if (key.Length != VaultFile.KeyBytes) return null;
        var s = parts.Sealed;
        var clear = new byte[s.Length - NonceBytes - TagBytes];
        try
        {
            using var gcm = new AesGcm(key, TagBytes);
            gcm.Decrypt(s.AsSpan(0, NonceBytes), s.AsSpan(NonceBytes + TagBytes), s.AsSpan(NonceBytes, TagBytes), clear,
                Aad(parts.HeaderBytes, parts.VaultBytes ?? []));
        }
        catch (AuthenticationTagMismatchException)
        {
            CryptographicOperations.ZeroMemory(clear);
            if (!parts.Header.NeedsBackupsPassword) throw new DamagedException("This settings copy is damaged, or was changed after it was saved.");
            return null;
        }
        try
        {
            var contents = JsonSerializer.Deserialize<Contents>(clear);
            if (contents is null || string.IsNullOrWhiteSpace(contents.ConfigJson))
                throw new DamagedException("This settings copy is damaged (it holds no settings).");
            return new Opened(parts.Header, parts.VaultBytes, contents, password);
        }
        catch (JsonException) { throw new DamagedException("This settings copy is damaged (its settings can't be read)."); }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    private static byte[] Aad(byte[] header, byte[] vault)
    {
        var aad = new byte[Marker.Length + header.Length + 32];
        Marker.CopyTo(aad, 0);
        header.CopyTo(aad, Marker.Length);
        SHA256.HashData(vault).CopyTo(aad, Marker.Length + header.Length);
        return aad;
    }

    private static Parts Split(byte[] bytes)
    {
        if (bytes.Length >= Marker.Length && bytes.AsSpan(0, 6).SequenceEqual("BSRECO"u8) && !bytes.AsSpan(0, Marker.Length).SequenceEqual(Marker)
            && bytes[6] == (byte)'V' && bytes[7] > Marker[7])
            throw new DamagedException("This settings copy was made by a newer version of Backspace. Use that version, or update this one.");
        if (bytes.Length < Marker.Length + 8 || !bytes.AsSpan(0, Marker.Length).SequenceEqual(Marker))
            throw new DamagedException("This file is not a settings copy this version of Backspace can read.");
        var at = Marker.Length;
        var headerLength = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at, 4)); at += 4;
        if (headerLength is <= 0 or > MaxHeaderBytes || at + headerLength + 4 > bytes.Length)
            throw new DamagedException("This settings copy is damaged (its header is cut short).");
        var headerBytes = bytes.AsSpan(at, headerLength).ToArray(); at += headerLength;
        Header header;
        try
        {
            using (var doc = JsonDocument.Parse(headerBytes))
                if (!doc.RootElement.TryGetProperty("v", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var version) || version > FormatVersion)
                    throw new DamagedException("This settings copy was made by a newer version of Backspace. Use that version, or update this one.");
            header = JsonSerializer.Deserialize<Header>(headerBytes) ?? throw new DamagedException("This settings copy is damaged (empty header).");
        }
        catch (JsonException) { throw new DamagedException("This settings copy is damaged (its header can't be read)."); }
        if (!VaultFile.IsId(header.SettingsId)) throw new DamagedException("This settings copy is damaged (its id can't be read).");
        if (header.Lock == LockBackupsPassword)
        {
            if (header.Iterations < VaultFile.MinimumIterations || header.Iterations > VaultFile.MaximumIterations
                || !TrySalt(header.Salt))
                throw new DamagedException("This settings copy is damaged (how it is locked can't be read).");
        }
        else if (header.Lock != LockNone) throw new DamagedException("This settings copy was made by a newer version of Backspace. Use that version, or update this one.");
        var vaultLength = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at, 4)); at += 4;
        if (vaultLength is < 0 or > MaxVaultBytes || at + vaultLength + NonceBytes + TagBytes > bytes.Length
            || (vaultLength > 0) != header.HasSavedPasswords)
            throw new DamagedException("This settings copy is damaged (it is cut short).");
        byte[]? vaultBytes = null;
        if (vaultLength > 0)
        {
            vaultBytes = bytes.AsSpan(at, vaultLength).ToArray(); at += vaultLength;
            try { VaultFile.Parse(vaultBytes); }
            catch (VaultFile.DamagedException ex) { throw new DamagedException("This settings copy is damaged: " + ex.Message); }
        }
        return new Parts(header, headerBytes, vaultBytes, bytes.AsSpan(at).ToArray());
    }

    private static bool TrySalt(string salt)
    {
        var buffer = new byte[SaltBytes];
        return Convert.TryFromBase64String(salt, buffer, out var written) && written == SaltBytes;
    }

    internal static string CurrentAppVersion()
    {
        var info = System.Reflection.Assembly.GetExecutingAssembly()
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "";
        var plus = info.IndexOf('+');
        return plus >= 0 ? info[..plus] : info;
    }

    // ---- The settings' id: names the copy at every destination ----

    internal const string IdFileName = "settings-copy-id";

    /// <summary>This Backspace folder's settings id, created the first time
    /// (by the app or the background service, whichever comes first). It
    /// travels with the folder and comes back with a recovered copy, so the
    /// computer that takes over writes the same file the old one reads.</summary>
    internal static string SettingsId(string? configRoot = null)
    {
        var path = Path.Combine(configRoot ?? ComputerClaim.PortableRoot(AppPaths.ConfigRoot), IdFileName);
        string? Read() => File.Exists(path) && FileAccessRetry.Get(() => File.ReadAllText(path), path).Trim() is { } id && VaultFile.IsId(id) ? id : null;
        if (Read() is { } existing) return existing;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var created = VaultFile.NewId();
        try
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(Encoding.ASCII.GetBytes(created));
            return created;
        }
        catch (IOException) when (Read() is { } raced) { return raced; }
    }

    /// <summary>Puts back the id of recovered settings.</summary>
    internal static void SetSettingsId(string id, string? configRoot = null)
    {
        if (!VaultFile.IsId(id)) throw new ArgumentException("Not a settings id.", nameof(id));
        var path = Path.Combine(configRoot ?? ComputerClaim.PortableRoot(AppPaths.ConfigRoot), IdFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        FileAccessRetry.Run(() => File.WriteAllText(path, id), path);
    }
}
