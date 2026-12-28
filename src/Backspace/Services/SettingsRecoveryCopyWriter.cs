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
/// brought up to date (U355; <see cref="SettingsRecoveryCopy"/>), locked the
/// way that destination's backups are. Before writing, the copy already there
/// is read: when another computer sharing these settings took over more
/// recently ("Make this my computer"), this computer adopts that and only
/// restores from then on, and the copy is left as it is. A copy that can't be
/// written never changes the backup's result; the reason is logged.
/// </summary>
internal static class SettingsRecoveryCopyWriter
{
    private static Serilog.ILogger Log => AppLogger.For(nameof(SettingsRecoveryCopyWriter));
    /// <summary>What was last written to each destination, kept on disk beside
    /// the settings so an unchanged copy isn't uploaded again after every
    /// backup (U424): on Windows each backup runs in a new worker, so a memory
    /// of it in the process was always empty and the copy went up every time.
    /// Per destination: the fingerprint of what the copy holds, and the hash of
    /// the bytes written, so a copy changed there since is written again.</summary>
    internal static string WrittenFile => Path.Combine(ComputerClaim.PortableRoot(AppPaths.ConfigRoot), "settings-copies.json");

    internal sealed record Written(string Fingerprint, string Bytes);
    /// <summary>Each destination's lock, kept so the backups' password isn't
    /// stretched again after every backup.</summary>
    private static readonly ConcurrentDictionary<string, (string Password, SettingsRecoveryCopy.Lock Lock)> s_locks = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> s_gates = new(StringComparer.Ordinal);
    internal static TimeSpan Limit { get; set; } = TimeSpan.FromMinutes(2);

    internal enum Outcome { Written, Unchanged, NotABackupStorage, Locked, TakenOverElsewhere, Failed, PasswordMissing }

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
        string? password;
        SettingsRecoveryPlace place;
        try
        {
            // The copy is locked like the backups: with their password, or
            // without one when they have none.
            password = destination.StoragePasswordRef is { Length: > 0 } reference && secrets.Get(reference) is { Length: > 0 } p ? p : null;
            place = SettingsRecoveryStorage.For(destination, secrets, config.RcloneOAuthApps);
        }
        catch (VaultLockedException) { return Outcome.Locked; }
        // Backups with a password whose password isn't here: the copy would be
        // readable by anyone who can open the destination (U456, GitHub issue
        // #4). The one there stays as it is.
        if (password is null && (destination.Encrypted || !string.IsNullOrEmpty(destination.StoragePasswordRef)))
        {
            Log.Warning("Settings copy not updated at {Destination}: the password of its backups is not among the saved passwords", destination.Name);
            return Outcome.PasswordMissing;
        }
        if (place.Folder is { } folder && !SettingsRecoveryStorage.IsStorageFolder(folder)) return Outcome.NotABackupStorage;
        var portable = ComputerClaim.PortableRoot(AppPaths.ConfigRoot);
        var settingsId = SettingsRecoveryCopy.SettingsId(portable);
        var name = SettingsRecoveryCopy.FileNameFor(settingsId);
        var configPath = Path.Combine(portable, "config.json");
        var configJson = FileAccessRetry.Get(() => File.ReadAllText(configPath, Encoding.UTF8), configPath);
        var claim = ComputerClaim.Read();

        var existing = await SettingsRecoveryStorage.ReadAsync(place, name, ct).ConfigureAwait(false);
        var seal = LockFor(destination.Id, settingsId, password, existing);

        // Another computer with these settings took over after this one
        // was chosen: it backs up from now on.
        if (existing is not null && NewerClaimElsewhere(existing, seal, claim) is { } newer)
        {
            ComputerClaim.Adopt(newer);
            Log.Warning("{Other} took over these settings on {Since:u} (found at {Destination}): this computer only restores from now on",
                newer.Name, newer.SinceUtc, destination.Name);
            return Outcome.TakenOverElsewhere;
        }

        // The saved passwords ride along when they have a password of their own.
        byte[]? vault = null;
        try { vault = secrets.ExportForRecoveryCopy(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or VaultLockedException) { Log.Debug(ex, "Saved passwords left out of the settings copy"); }
        // The copy carries the runs too, so a computer that gets these
        // settings back can say when this one last backed up. They are kept
        // beside the settings (U424): the copy is written again when a setting
        // changes, and otherwise at most once a day, with the newest success.
        var runs = RunStateFile.Split(System.Text.Json.JsonSerializer.SerializeToNode(config, ConfigStore.Json)!.AsObject()).ToJsonString();
        var copyJson = RunStateFile.Merge(configJson, runs, out _);
        var newest = config.Backups.Select(b => b.LastSuccessUtc).Max();
        var fingerprint = Fingerprint(vault, configJson + "|" + newest?.ToString("yyyy-MM-dd"), claim, seal);
        if (existing is not null && WrittenTo(destination.Id) is { } last && last.Fingerprint == fingerprint
            && last.Bytes == Convert.ToHexString(SHA256.HashData(existing))) return Outcome.Unchanged;
        var bytes = SettingsRecoveryCopy.Seal(new SettingsRecoveryCopy.Source(settingsId, destination.Id, copyJson, claim,
            ComputerClaim.ThisName(), DateTime.UtcNow, SettingsRecoveryCopy.CurrentAppVersion(), config.Backups.Count), seal, vault);
        await SettingsRecoveryStorage.WriteAsync(place, name, bytes, ct).ConfigureAwait(false);
        Remember(destination.Id, new Written(fingerprint, Convert.ToHexString(SHA256.HashData(bytes))));
        Log.Information("Settings copy updated at {Destination} ({Lock})", destination.Name,
            password is null ? "no password, like its backups" : "locked with its backups' password");
        return Outcome.Written;
    }

    /// <summary>The lock for a destination's copy: none for backups without a
    /// password; otherwise the one kept from before, the existing copy's
    /// (same salt) when the password opens it, or a new one.</summary>
    private static SettingsRecoveryCopy.Lock LockFor(string destinationId, string settingsId, string? password, byte[]? existing)
    {
        if (password is null) { s_locks.TryRemove(destinationId, out _); return SettingsRecoveryCopy.Lock.None(settingsId); }
        if (s_locks.TryGetValue(destinationId, out var kept) && kept.Password == password) return kept.Lock;
        SettingsRecoveryCopy.Lock? seal = null;
        if (existing is not null)
        {
            try
            {
                seal = SettingsRecoveryCopy.LockOf(existing, password);
                if (seal is not null && SettingsRecoveryCopy.OpenWith(existing, seal) is null) seal = null;
            }
            catch (IOException) { seal = null; }
        }
        seal ??= SettingsRecoveryCopy.Lock.WithPassword(password);
        s_locks[destinationId] = (password, seal);
        return seal;
    }

    /// <summary>The claim in a copy, when it names another computer and is
    /// newer than this folder's own.</summary>
    internal static ComputerClaim.Claim? NewerClaimElsewhere(byte[] copy, SettingsRecoveryCopy.Lock seal, ComputerClaim.Claim? mine)
    {
        SettingsRecoveryCopy.Opened? opened;
        try { opened = SettingsRecoveryCopy.OpenWith(copy, seal); }
        catch (IOException) { return null; }
        if (opened?.Contents.Claim is not { } theirs || ComputerClaim.ThisId() is not { } me) return null;
        if (string.Equals(theirs.Id, me, StringComparison.Ordinal)) return null;
        if (mine is not null && !string.Equals(mine.Id, me, StringComparison.Ordinal)) return null; // Already restore-only.
        return mine is null || theirs.SinceUtc > mine.SinceUtc ? theirs : null;
    }

    private static string Fingerprint(byte[]? vault, string config, ComputerClaim.Claim? claim, SettingsRecoveryCopy.Lock seal)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(vault ?? []);
        hash.AppendData(Encoding.UTF8.GetBytes(config));
        hash.AppendData(Encoding.UTF8.GetBytes(claim is null ? "" : $"{claim.Id}|{claim.Name}|{claim.SinceUtc:o}"));
        hash.AppendData(Encoding.UTF8.GetBytes(seal.Kind + "|" + seal.Salt));
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static Dictionary<string, Written> ReadWritten(string path)
    {
        try
        {
            if (!File.Exists(path)) return new(StringComparer.Ordinal);
            var text = FileAccessRetry.Get(() => File.ReadAllText(path, Encoding.UTF8), path);
            return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, Written>>(text) is { } read
                ? new(read, StringComparer.Ordinal) : new(StringComparer.Ordinal);
        }
        // Unreadable: the copies are written again, once.
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException) { return new(StringComparer.Ordinal); }
    }

    internal static Written? WrittenTo(string destinationId)
    {
        var path = WrittenFile;
        using var transaction = StateFileLock.Acquire(path);
        return ReadWritten(path).GetValueOrDefault(destinationId);
    }

    private static void Remember(string destinationId, Written written)
    {
        var path = WrittenFile;
        try
        {
            using var transaction = StateFileLock.Acquire(path);
            var all = ReadWritten(path);
            all[destinationId] = written;
            TestRestoreContext.WriteAtomic(path, all);
        }
        // Not remembered: the copy is only written again next time.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug(ex, "What was written to {Destination} is not remembered", destinationId); }
    }

    internal static void ForgetForTests()
    {
        s_locks.Clear();
        try { File.Delete(WrittenFile); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
