using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;

namespace Backspace.Services;

/// <summary>
/// After each backup that reached a destination, its settings copy there is
/// brought up to date (U355; <see cref="SettingsRecoveryCopy"/>). Before
/// writing, the copy already there is read: when another computer sharing
/// these settings took over more recently ("Make this my computer"), this
/// computer adopts that and only restores from then on, and the copy is left
/// as it is. A copy that can't be written never changes the backup's result;
/// the reason is logged.
/// </summary>
internal static class SettingsRecoveryCopyWriter
{
    private static Serilog.ILogger Log => AppLogger.For(nameof(SettingsRecoveryCopyWriter));
    /// <summary>What was last written to each destination by this process,
    /// so an unchanged copy isn't uploaded again after every backup.</summary>
    private static readonly ConcurrentDictionary<string, string> s_written = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> s_gates = new(StringComparer.Ordinal);
    private static int s_toldNoPassword;
    internal static TimeSpan Limit { get; set; } = TimeSpan.FromMinutes(2);

    internal enum Outcome { Written, Unchanged, NotABackupStorage, NoCopyWithoutPassword, Locked, TakenOverElsewhere, Failed }

    /// <summary>The destinations a run reached: a part that ended well.</summary>
    internal static IReadOnlyList<Destination> Reached(Backup backup, RunRecord result, AppConfig config)
    {
        if (result.Status is not (BackupRunStatus.Success or BackupRunStatus.Warning)) return [];
        var reached = result.Cells.Where(c => c.Status is BackupRunStatus.Success or BackupRunStatus.Warning && !c.StoppedByYou)
            .Select(c => c.DestinationId is { Length: > 0 } id ? id : config.Destinations.FirstOrDefault(d => d.Name == c.DestinationName)?.Id)
            .Where(id => id is not null).ToHashSet(StringComparer.Ordinal);
        return config.Destinations.Where(d => reached.Contains(d.Id) && backup.Targets.Any(t => t.DestinationId == d.Id)).ToList();
    }

    internal static async Task AfterBackupAsync(Backup backup, RunRecord result, ConfigStore config, SecretsStore secrets)
    {
        foreach (var destination in Reached(backup, result, config.Current))
        {
            using var limit = new CancellationTokenSource(Limit);
            try { await UpdateAsync(destination, config.Current, secrets, limit.Token).ConfigureAwait(false); }
            catch (Exception ex) { SettingsRecoveryStorage.LogFailure(ex, destination.Name); }
        }
    }

    internal static async Task<Outcome> UpdateAsync(Destination destination, AppConfig config, SecretsStore secrets, CancellationToken ct)
    {
        var gate = s_gates.GetOrAdd(destination.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try { return await UpdateLockedAsync(destination, config, secrets, ct).ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    private static async Task<Outcome> UpdateLockedAsync(Destination destination, AppConfig config, SecretsStore secrets, CancellationToken ct)
    {
        if (secrets.State != VaultState.Unlocked) return Outcome.Locked;
        var exported = secrets.ExportForRecoveryCopy();
        if (exported is not { } vault)
        {
            if (secrets.State == VaultState.Unlocked && secrets.NoPassword && Interlocked.Exchange(ref s_toldNoPassword, 1) == 0)
                Log.Information("No settings copy is kept with the backups: the saved passwords have no password of their own");
            return secrets.NoPassword ? Outcome.NoCopyWithoutPassword : Outcome.Locked;
        }
        try
        {
            var place = SettingsRecoveryStorage.For(destination, secrets, config.RcloneOAuthApps);
            if (place.Folder is { } folder && !SettingsRecoveryStorage.IsStorageFolder(folder)) return Outcome.NotABackupStorage;
            var vaultId = VaultFile.Parse(vault.VaultBytes).Id;
            var name = SettingsRecoveryCopy.FileNameFor(vaultId);
            var portable = ComputerClaim.PortableRoot(AppPaths.ConfigRoot);
            var configPath = Path.Combine(portable, "config.json");
            var configJson = FileAccessRetry.Get(() => File.ReadAllText(configPath, Encoding.UTF8), configPath);
            var claim = ComputerClaim.Read();

            // Another computer with these settings took over after this one
            // was chosen: it backs up from now on.
            var existing = await SettingsRecoveryStorage.ReadAsync(place, name, ct).ConfigureAwait(false);
            if (existing is not null && NewerClaimElsewhere(existing, vault.Key, claim) is { } newer)
            {
                ComputerClaim.Adopt(newer);
                Log.Warning("{Other} took over these settings on {Since:u} (found at {Destination}): this computer only restores from now on",
                    newer.Name, newer.SinceUtc, destination.Name);
                return Outcome.TakenOverElsewhere;
            }

            var fingerprint = Fingerprint(vault.VaultBytes, configJson, claim);
            if (existing is not null && s_written.TryGetValue(destination.Id, out var last) && last == fingerprint) return Outcome.Unchanged;
            var bytes = SettingsRecoveryCopy.Seal(vault.VaultBytes, vault.Key, configJson, claim, ComputerClaim.ThisName(), DateTime.UtcNow,
                SettingsRecoveryCopy.CurrentAppVersion(), config.Backups.Count);
            await SettingsRecoveryStorage.WriteAsync(place, name, bytes, ct).ConfigureAwait(false);
            s_written[destination.Id] = fingerprint;
            Log.Information("Settings copy updated at {Destination}", destination.Name);
            return Outcome.Written;
        }
        finally { CryptographicOperations.ZeroMemory(vault.Key); }
    }

    /// <summary>The claim in a copy, when it names another computer and is
    /// newer than this folder's own.</summary>
    internal static ComputerClaim.Claim? NewerClaimElsewhere(byte[] copy, byte[] key, ComputerClaim.Claim? mine)
    {
        SettingsRecoveryCopy.Opened? opened;
        try { opened = SettingsRecoveryCopy.OpenWithKey(copy, key); }
        catch (IOException) { return null; }
        if (opened?.Contents.Claim is not { } theirs || ComputerClaim.ThisId() is not { } me) return null;
        if (string.Equals(theirs.Id, me, StringComparison.Ordinal)) return null;
        if (mine is not null && !string.Equals(mine.Id, me, StringComparison.Ordinal)) return null; // Already restore-only.
        return mine is null || theirs.SinceUtc > mine.SinceUtc ? theirs : null;
    }

    private static string Fingerprint(byte[] vault, string config, ComputerClaim.Claim? claim)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(vault);
        hash.AppendData(Encoding.UTF8.GetBytes(config));
        hash.AppendData(Encoding.UTF8.GetBytes(claim is null ? "" : $"{claim.Id}|{claim.Name}|{claim.SinceUtc:o}"));
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal static void ForgetForTests() => s_written.Clear();
}
