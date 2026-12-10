using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;

namespace Backspace.Services;

/// <summary>
/// Bringing settings back from a copy kept with the backups (U355): find
/// the copies in a place, open one (with the backups' password when those
/// backups have one), and put its settings and "which computer backs up" in
/// place. The sign-in made for the search and the backups' password typed
/// are kept for that destination; the other saved passwords come back only
/// when their own password is typed, otherwise each is asked when first
/// needed. Whatever they replace is kept beside them. Nothing runs afterwards
/// until the person chooses whether this computer only restores or backs up
/// from now on (<see cref="ComputerClaim"/>): the computer named in the copy
/// stays the one that backs up until then.
/// </summary>
internal static class SettingsRecovery
{
    private static Serilog.ILogger Log => AppLogger.For(nameof(SettingsRecovery));

    /// <summary>One copy found: where, and what it says about itself.</summary>
    internal sealed record Found(SettingsRecoveryPlace Place, string RelativePath, byte[] Bytes, SettingsRecoveryCopy.Header Header);

    /// <summary>The copies in a place, newest first. Copies of the same
    /// settings found at several destinations are shown once, the newest.</summary>
    internal static async Task<IReadOnlyList<Found>> FindAsync(SettingsRecoveryPlace place, CancellationToken ct)
    {
        var paths = await SettingsRecoveryStorage.FindAsync(place, ct).ConfigureAwait(false);
        var found = new List<Found>();
        foreach (var path in paths)
        {
            var bytes = await SettingsRecoveryStorage.ReadAsync(place, path, ct).ConfigureAwait(false);
            if (bytes is null) continue;
            try { found.Add(new Found(place, path, bytes, SettingsRecoveryCopy.Peek(bytes))); }
            catch (IOException ex) { Log.Warning("A settings copy at {Path} was skipped: {Reason}", path, ex.Message); }
        }
        return Newest(found);
    }

    internal static IReadOnlyList<Found> Newest(IEnumerable<Found> found)
        => found.GroupBy(f => f.Header.SettingsId, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(f => f.Header.SavedUtc).First())
            .OrderByDescending(f => f.Header.SavedUtc).ToList();

    /// <summary>What an opened copy holds, to show before anything changes:
    /// the destination it was found at, and what is asked again later when
    /// the saved passwords don't come back with it.</summary>
    internal sealed record Summary(string Computer, DateTime SavedUtc, IReadOnlyList<string> Backups, IReadOnlyList<string> Destinations,
        AppConfig Config, Destination? FoundAt, IReadOnlyList<string> AskedLater);

    internal static Summary Describe(SettingsRecoveryCopy.Opened opened)
    {
        var config = ConfigStore.ParseRecovered(opened.Contents.ConfigJson);
        var foundAt = config.Destinations.FirstOrDefault(d => d.Id == opened.Header.DestinationId);
        return new Summary(opened.Header.Computer, opened.Header.SavedUtc,
            config.Backups.Select(b => b.Name).ToList(), config.Destinations.Select(d => d.Name).ToList(), config, foundAt,
            AskedLater(config, foundAt));
    }

    /// <summary>The passwords and sign-ins asked again when the saved
    /// passwords don't come back: everything but the destination the copy
    /// was found at, whose sign-in and backups' password the search gives.</summary>
    internal static IReadOnlyList<string> AskedLater(AppConfig config, Destination? foundAt)
    {
        var later = new List<string>();
        foreach (var d in config.Destinations.Where(d => d.Id != foundAt?.Id))
        {
            var needs = new List<string>();
            if (d.Kind.IsCloud() && d.Kind != DestinationKind.S3Compatible) needs.Add("sign in again");
            if (d.Kind == DestinationKind.S3Compatible && (d.S3AccessKeyRef is { Length: > 0 } || d.S3SecretKeyRef is { Length: > 0 })) needs.Add("its keys");
            if (d.NetworkPasswordRef is { Length: > 0 }) needs.Add("the share's password");
            if (d.StoragePasswordRef is { Length: > 0 }) needs.Add("its backups' password");
            if (needs.Count > 0) later.Add($"{d.Name}: {string.Join(", ", needs)}");
        }
        if (config.Mail.ResendApiKeyRef is { Length: > 0 } || config.Mail.MailgunApiKeyRef is { Length: > 0 }) later.Add("Email alerts: the email service's key");
        if (config.Monitoring.HealthchecksApiKeyRef is { Length: > 0 }) later.Add("Monitoring: the Healthchecks key");
        return later;
    }

    /// <summary>Whether the copy's saved passwords open with this password.</summary>
    internal static bool OpensSavedPasswords(SettingsRecoveryCopy.Opened opened, string password)
    {
        if (opened.VaultBytes is null || string.IsNullOrEmpty(password)) return false;
        var parsed = VaultFile.Parse(opened.VaultBytes);
        var key = VaultFile.Unwrap(parsed, password);
        if (key is null) return false;
        try { return VaultFile.OpenBody(parsed, key) is not null; }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(key); }
    }

    /// <summary>The suffix kept files get: <c>config.json.before-recovery-…</c>.</summary>
    internal static string KeptSuffix(DateTime nowUtc) => $".before-recovery-{nowUtc:yyyyMMdd-HHmmss-fff}";

    /// <summary>What the search signed in with, kept for the destination the
    /// copy was found at so it isn't asked again.</summary>
    internal sealed record SignIn(string? TokenJson = null, string? S3AccessKey = null, string? S3SecretKey = null);

    internal enum Applied { Done, WrongSavedPasswordsPassword, NoPlaceForPasswords }

    /// <summary>Puts the copy's settings in place. Nothing changes when the
    /// saved-passwords password typed doesn't open them, or when a password
    /// to keep has nowhere to go (saved passwords declined).</summary>
    internal static async Task<Applied> ApplyAsync(SettingsRecoveryCopy.Opened opened, string? savedPasswordsPassword, SignIn? signIn,
        ConfigStore config, SecretsStore secrets, Func<string, Task<bool>>? ensureWritable = null)
    {
        var summary = Describe(opened);
        var bringBackSaved = !string.IsNullOrEmpty(savedPasswordsPassword);
        if (bringBackSaved && !OpensSavedPasswords(opened, savedPasswordsPassword!)) return Applied.WrongSavedPasswordsPassword;
        var keep = ToKeep(summary.FoundAt, opened.BackupsPassword, signIn);
        // Somewhere to keep them, asked before anything changes: on a new
        // computer, choosing a password for saved passwords (or none).
        if (keep.Count > 0 && !bringBackSaved)
        {
            ensureWritable ??= reason => VaultGate.EnsureWritableAsync(reason, secrets);
            var what = new List<string>();
            if (keep.Any(k => k.Reference == summary.FoundAt!.StoragePasswordRef)) what.Add("the password of its backups");
            if (keep.Any(k => k.Reference == summary.FoundAt!.OAuthTokenRef)) what.Add("your sign-in");
            if (keep.Any(k => k.Reference == summary.FoundAt!.S3AccessKeyRef || k.Reference == summary.FoundAt!.S3SecretKeyRef)) what.Add("its keys");
            if (!await ensureWritable($"Backspace keeps {string.Join(" and ", what)} for {summary.FoundAt!.Name} in its saved passwords, so you aren't asked again.").ConfigureAwait(false))
                return Applied.NoPlaceForPasswords;
        }

        var suffix = KeptSuffix(DateTime.UtcNow);
        // First the computer that backs up, so that nothing can start from
        // here while the rest is put back: the copy's own, or, from a
        // computer that couldn't be told apart, its name.
        var claimPath = ComputerClaim.PathOf();
        var claim = opened.Contents.Claim ?? new ComputerClaim.Claim("unknown-" + opened.Header.SettingsId[..12],
            opened.Header.Computer is { Length: > 0 } n ? n : "another computer", opened.Header.SavedUtc);
        var previousClaim = File.Exists(claimPath) ? File.ReadAllBytes(claimPath) : null;
        if (previousClaim is not null) File.WriteAllBytes(claimPath + suffix, previousClaim);
        ComputerClaim.Adopt(claim);
        if (bringBackSaved && !secrets.ReplaceWithRecovered(opened.VaultBytes!, savedPasswordsPassword!, suffix))
        {
            // Put the claim back as it was.
            if (previousClaim is not null) { File.WriteAllBytes(claimPath, previousClaim); File.Delete(claimPath + suffix); }
            else File.Delete(claimPath);
            return Applied.WrongSavedPasswordsPassword;
        }
        SettingsRecoveryCopy.SetSettingsId(opened.Header.SettingsId);
        config.ReplaceWithRecovered(summary.Config, suffix);
        foreach (var (reference, value) in keep) secrets.Set(reference, value);
        Log.Information("Settings brought back from {Computer}'s copy of {Saved:u}: {Backups} backups, {Destinations} destinations; saved passwords {Saved2}",
            summary.Computer, summary.SavedUtc, summary.Backups.Count, summary.Destinations.Count,
            bringBackSaved ? "brought back" : "not brought back: each is asked when first needed");
        return Applied.Done;
    }

    /// <summary>The credentials of the destination the copy was found at:
    /// the backups' password that opened it, and the search's sign-in.</summary>
    private static List<(string Reference, string Value)> ToKeep(Destination? foundAt, string? backupsPassword, SignIn? signIn)
    {
        var keep = new List<(string, string)>();
        if (foundAt is null) return keep;
        if (foundAt.StoragePasswordRef is { Length: > 0 } storage && !string.IsNullOrEmpty(backupsPassword)) keep.Add((storage, backupsPassword));
        if (foundAt.OAuthTokenRef is { Length: > 0 } token && signIn?.TokenJson is { Length: > 0 } json) keep.Add((token, json));
        if (foundAt.S3AccessKeyRef is { Length: > 0 } access && signIn?.S3AccessKey is { Length: > 0 } a) keep.Add((access, a));
        if (foundAt.S3SecretKeyRef is { Length: > 0 } secret && signIn?.S3SecretKey is { Length: > 0 } k) keep.Add((secret, k));
        return keep;
    }

    /// <summary>A cloud storage signed in to for the search only: its sign-in
    /// is not saved anywhere, and its rclone file is removed afterwards.</summary>
    internal sealed class SignedInCloud : IDisposable
    {
        private readonly string _configPath;
        internal SettingsRecoveryPlace Place { get; }

        internal SignedInCloud(DestinationKind kind, string tokenJson, OAuth.OneDriveIdentity? oneDrive, IReadOnlyList<RcloneOAuthApp> apps, string display)
        {
            var destination = new Destination
            {
                Name = display, Kind = kind, OAuthTokenRef = "recovery", CloudAppFolderOnly = true,
                OneDriveDriveId = oneDrive?.Id, OneDriveDriveType = oneDrive?.DriveType, OneDriveAppFolderId = oneDrive?.AppFolderId,
            };
            Directory.CreateDirectory(EngineWorkPaths.RcloneRemotesDir);
            _configPath = Path.Combine(EngineWorkPaths.RcloneRemotesDir, "recovery-" + Guid.NewGuid().ToString("N") + ".conf");
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(_configPath, options))
            using (var writer = new StreamWriter(stream))
                writer.Write(RcloneConfigBuilder.Render([destination], apps, _ => tokenJson));
            Place = new SettingsRecoveryPlace(display, RcloneTarget: ResticUriResolver.RcloneRemoteNameFor(destination) + ":",
                Environment: new Dictionary<string, string> { ["RCLONE_CONFIG"] = _configPath });
        }

        public void Dispose()
        {
            try { File.Delete(_configPath); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
