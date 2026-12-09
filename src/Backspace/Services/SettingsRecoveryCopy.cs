using System;
using System.Buffers.Binary;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Backspace.Services;

/// <summary>
/// A copy of Backspace's settings kept with the backups themselves (U355,
/// owner, 9 December 2026): after a stolen computer, a reinstalled system or
/// on a borrowed laptop, signing in to the place the backups are and typing
/// the saved-passwords password brings back every backup, destination and
/// saved password, without the Backspace folder.
///
/// <para>One file per set of settings at the root of each destination's
/// backup storage, <c>backspace-settings-&lt;id&gt;.bin</c>. Layout: the
/// 8-byte marker <c>BSRECOV1</c>, a 4-byte little-endian header length, a
/// UTF-8 JSON header (computer name, date, version: shown before the password
/// is typed), a 4-byte length and the saved-passwords file itself
/// (<see cref="VaultFile"/>, its credentials sealed as always), then a 12-byte
/// nonce, a 16-byte tag and the AES-256-GCM ciphertext of the settings,
/// sealed with the same vault key. The password opens the embedded vault's
/// key, which opens both. The header is authenticated with the settings, so
/// its name or date can't be swapped.</para>
///
/// <para>Saved passwords without a password of their own are never copied:
/// the copy would put the backups' own password beside them for anyone who
/// can read the destination.</para>
/// </summary>
internal static class SettingsRecoveryCopy
{
    internal const int FormatVersion = 1;
    private const int NonceBytes = 12, TagBytes = 16, MaxHeaderBytes = 64 * 1024, MaxVaultBytes = 16 * 1024 * 1024;
    private static readonly byte[] Marker = "BSRECOV1"u8.ToArray();
    private static readonly Regex NamePattern = new(@"^backspace-settings-[0-9a-f]{12}\.bin$", RegexOptions.CultureInvariant);

    /// <summary>The copy's name: one per set of saved passwords, so two
    /// computers with their own settings never replace each other's copy.</summary>
    internal static string FileNameFor(string vaultId) => "backspace-settings-" + vaultId[..12] + ".bin";
    internal static bool IsCopyName(string name) => NamePattern.IsMatch(name);
    /// <summary>For listing: every copy, whatever its settings.</summary>
    internal const string FilePattern = "backspace-settings-*.bin";

    internal sealed class Header
    {
        [JsonPropertyName("v")] public int V { get; set; }
        [JsonPropertyName("vault")] public string VaultId { get; set; } = "";
        [JsonPropertyName("computer")] public string Computer { get; set; } = "";
        [JsonPropertyName("saved")] public DateTime SavedUtc { get; set; }
        [JsonPropertyName("version")] public string AppVersion { get; set; } = "";
        [JsonPropertyName("backups")] public int Backups { get; set; }
    }

    internal sealed class Contents
    {
        [JsonPropertyName("config")] public string ConfigJson { get; set; } = "";
        [JsonPropertyName("claim")] public ComputerClaim.Claim? Claim { get; set; }
    }

    /// <summary>An opened copy: what it holds, and the saved-passwords file to
    /// put back as it was.</summary>
    internal sealed record Opened(Header Header, byte[] VaultBytes, Contents Contents);

    internal sealed class DamagedException(string message) : System.IO.IOException(message);

    private sealed record Parts(Header Header, byte[] HeaderBytes, byte[] VaultBytes, VaultFile.Parsed Vault, byte[] Sealed);

    internal static byte[] Seal(byte[] vaultBytes, byte[] key, string configJson, ComputerClaim.Claim? claim,
        string computer, DateTime savedUtc, string appVersion, int backups)
    {
        var vault = VaultFile.Parse(vaultBytes);
        if (vault.Header.NoPassword) throw new InvalidOperationException("Saved passwords without a password are never copied to a destination.");
        if (VaultFile.OpenBody(vault, key) is null) throw new InvalidOperationException("This key does not open these saved passwords.");
        var header = JsonSerializer.SerializeToUtf8Bytes(new Header
        {
            V = FormatVersion, VaultId = vault.Id, Computer = computer, SavedUtc = savedUtc, AppVersion = appVersion, Backups = backups,
        });
        var clear = JsonSerializer.SerializeToUtf8Bytes(new Contents { ConfigJson = configJson, Claim = claim });
        try
        {
            var output = new byte[Marker.Length + 4 + header.Length + 4 + vaultBytes.Length + NonceBytes + TagBytes + clear.Length];
            var at = 0;
            Marker.CopyTo(output, at); at += Marker.Length;
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(at, 4), header.Length); at += 4;
            header.CopyTo(output, at); at += header.Length;
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(at, 4), vaultBytes.Length); at += 4;
            vaultBytes.CopyTo(output, at); at += vaultBytes.Length;
            var nonce = output.AsSpan(at, NonceBytes);
            RandomNumberGenerator.Fill(nonce);
            using var gcm = new AesGcm(key, TagBytes);
            gcm.Encrypt(nonce, clear, output.AsSpan(at + NonceBytes + TagBytes), output.AsSpan(at + NonceBytes, TagBytes),
                Aad(header, vaultBytes));
            return output;
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    /// <summary>What a copy says about itself, readable without the password.</summary>
    internal static Header Peek(byte[] bytes) => Split(bytes).Header;

    /// <summary>The copy's settings, or null when the password doesn't open them.</summary>
    internal static Opened? Open(byte[] bytes, string password)
    {
        var parts = Split(bytes);
        var key = VaultFile.Unwrap(parts.Vault, password);
        if (key is null) return null;
        try { return Decrypt(parts, key); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    /// <summary>With the vault key this computer already has (the copy
    /// written by a computer sharing these saved passwords). Null when the
    /// key doesn't open it.</summary>
    internal static Opened? OpenWithKey(byte[] bytes, byte[] key) => Decrypt(Split(bytes), key);

    private static Opened? Decrypt(Parts parts, byte[] key)
    {
        if (key.Length != VaultFile.KeyBytes) return null;
        var s = parts.Sealed;
        var clear = new byte[s.Length - NonceBytes - TagBytes];
        try
        {
            using var gcm = new AesGcm(key, TagBytes);
            gcm.Decrypt(s.AsSpan(0, NonceBytes), s.AsSpan(NonceBytes + TagBytes), s.AsSpan(NonceBytes, TagBytes), clear,
                Aad(parts.HeaderBytes, parts.VaultBytes));
        }
        catch (AuthenticationTagMismatchException) { CryptographicOperations.ZeroMemory(clear); return null; }
        try
        {
            var contents = JsonSerializer.Deserialize<Contents>(clear);
            if (contents is null || string.IsNullOrWhiteSpace(contents.ConfigJson))
                throw new DamagedException("This settings copy is damaged (it holds no settings).");
            return new Opened(parts.Header, parts.VaultBytes, contents);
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
        if (bytes.Length < Marker.Length + 8 || !bytes.AsSpan(0, Marker.Length).SequenceEqual(Marker))
            throw new DamagedException("This file is not a Backspace settings copy.");
        var at = Marker.Length;
        var headerLength = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at, 4)); at += 4;
        if (headerLength is <= 0 or > MaxHeaderBytes || at + headerLength + 4 > bytes.Length)
            throw new DamagedException("This settings copy is damaged (its header is cut short).");
        var headerBytes = bytes.AsSpan(at, headerLength).ToArray(); at += headerLength;
        Header header;
        try
        {
            using (var doc = JsonDocument.Parse(headerBytes))
                if (!doc.RootElement.TryGetProperty("v", out var v) || v.ValueKind != JsonValueKind.Number || v.GetInt32() > FormatVersion)
                    throw new DamagedException("This settings copy was made by a newer version of Backspace. Use that version, or update this one.");
            header = JsonSerializer.Deserialize<Header>(headerBytes) ?? throw new DamagedException("This settings copy is damaged (empty header).");
        }
        catch (JsonException) { throw new DamagedException("This settings copy is damaged (its header can't be read)."); }
        var vaultLength = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at, 4)); at += 4;
        if (vaultLength is <= 0 or > MaxVaultBytes || at + vaultLength + NonceBytes + TagBytes > bytes.Length)
            throw new DamagedException("This settings copy is damaged (it is cut short).");
        var vaultBytes = bytes.AsSpan(at, vaultLength).ToArray(); at += vaultLength;
        VaultFile.Parsed vault;
        try { vault = VaultFile.Parse(vaultBytes); }
        catch (VaultFile.DamagedException ex) { throw new DamagedException("This settings copy is damaged: " + ex.Message); }
        if (vault.Id != header.VaultId) throw new DamagedException("This settings copy is damaged (its parts don't belong together).");
        return new Parts(header, headerBytes, vaultBytes, vault, bytes.AsSpan(at).ToArray());
    }

    internal static string CurrentAppVersion()
    {
        var info = System.Reflection.Assembly.GetExecutingAssembly()
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "";
        var plus = info.IndexOf('+');
        return plus >= 0 ? info[..plus] : info;
    }
}
