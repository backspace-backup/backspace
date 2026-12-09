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
/// the copies in a place, open one with the saved-passwords password, and
/// put its settings, saved passwords and "which computer backs up" in place.
/// Whatever they replace is kept beside them. Nothing runs afterwards until
/// the person chooses whether this computer only restores or backs up from
/// now on (<see cref="ComputerClaim"/>): the computer named in the copy stays
/// the one that backs up until then.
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
        => found.GroupBy(f => f.Header.VaultId, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(f => f.Header.SavedUtc).First())
            .OrderByDescending(f => f.Header.SavedUtc).ToList();

    /// <summary>What an opened copy holds, to show before anything changes.</summary>
    internal sealed record Summary(string Computer, DateTime SavedUtc, IReadOnlyList<string> Backups, IReadOnlyList<string> Destinations, AppConfig Config);

    internal static Summary Describe(SettingsRecoveryCopy.Opened opened)
    {
        var config = ConfigStore.ParseRecovered(opened.Contents.ConfigJson);
        return new Summary(opened.Header.Computer, opened.Header.SavedUtc,
            config.Backups.Select(b => b.Name).ToList(), config.Destinations.Select(d => d.Name).ToList(), config);
    }

    /// <summary>The suffix kept files get: <c>config.json.before-recovery-…</c>.</summary>
    internal static string KeptSuffix(DateTime nowUtc) => $".before-recovery-{nowUtc:yyyyMMdd-HHmmss}";

    /// <summary>Puts the copy's settings in place. False, and nothing changed,
    /// when the password doesn't open its saved passwords.</summary>
    internal static bool Apply(SettingsRecoveryCopy.Opened opened, string password, ConfigStore config, SecretsStore secrets)
    {
        var summary = Describe(opened);
        var suffix = KeptSuffix(DateTime.UtcNow);
        // First the computer that backs up, so that nothing can start from
        // here while the rest is put back: the copy's own, or, from a
        // computer that couldn't be told apart, its name.
        var claimPath = ComputerClaim.PathOf();
        var claim = opened.Contents.Claim ?? new ComputerClaim.Claim("unknown-" + opened.Header.VaultId[..12],
            opened.Header.Computer is { Length: > 0 } n ? n : "another computer", opened.Header.SavedUtc);
        var previousClaim = File.Exists(claimPath) ? File.ReadAllBytes(claimPath) : null;
        if (previousClaim is not null) File.WriteAllBytes(claimPath + suffix, previousClaim);
        ComputerClaim.Adopt(claim);
        if (!secrets.ReplaceWithRecovered(opened.VaultBytes, password, suffix))
        {
            // Put the claim back as it was.
            if (previousClaim is not null) { File.WriteAllBytes(claimPath, previousClaim); File.Delete(claimPath + suffix); }
            else File.Delete(claimPath);
            return false;
        }
        config.ReplaceWithRecovered(summary.Config, suffix);
        Log.Information("Settings brought back from {Computer}'s copy of {Saved:u}: {Backups} backups, {Destinations} destinations",
            summary.Computer, summary.SavedUtc, summary.Backups.Count, summary.Destinations.Count);
        return true;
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
