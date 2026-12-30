using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;

namespace Backspace.Services;

/// <summary>
/// Commands for scripts and AI agents (U195, owner, 11 November 2026: "Is our
/// app easy to use by an AI agent which would want to set up backup on behalf
/// of the user"). Each prints one JSON document on standard output, also when
/// it fails (<c>{"error": …}</c>), and ends with one of <see cref="Exit"/>.
/// Passwords and keys are read from standard input, never from the command
/// line. The same on Windows, macOS and Linux.
/// </summary>
internal static class AgentCommands
{
    /// <summary>Exit codes, the same for every command (also --run, --check
    /// and --prune).</summary>
    internal static class Exit
    {
        internal const int Ok = 0;
        internal const int Failed = 1;          // the backup, check or restore ran and failed
        internal const int Usage = 2;           // wrong arguments, or no backup of that name
        internal const int Settings = 3;        // the settings can't be read, or this version refuses them
        internal const int Credentials = 4;     // saved passwords locked or unavailable; the service could not run it
        internal const int Rejected = 5;        // the JSON given was refused: nothing was saved
    }

    internal static readonly string[] Names = ["--status", "--backups", "--history", "--snapshots", "--restore", "--add-destination", "--add-backup"];

    internal static bool Handles(string[] args) => args.Length > 0 && Names.Contains(args[0]);

    internal static readonly JsonSerializerOptions Output = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        // Quotes and accents as written: read by people as well as programs.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private sealed class Refused(int code, string message) : Exception(message) { public int Code { get; } = code; }

    /// <param name="progress">Standard error: what a command waits for, as
    /// one JSON line each (the address of a cloud sign-in). Standard output
    /// keeps its one document.</param>
    internal static async Task<int> RunAsync(string[] args, TextReader input, TextWriter output, CancellationToken ct, TextWriter? progress = null)
    {
        try
        {
            var result = await DispatchAsync(args, input, progress ?? TextWriter.Null, ct).ConfigureAwait(false);
            await output.WriteLineAsync(result.ToJsonString(Output)).ConfigureAwait(false);
            return result["ok"]?.GetValue<bool>() == false ? Exit.Failed : Exit.Ok;
        }
        catch (Refused refused)
        {
            await output.WriteLineAsync(new JsonObject { ["error"] = refused.Message, ["exitCode"] = refused.Code }.ToJsonString(Output)).ConfigureAwait(false);
            return refused.Code;
        }
        catch (OperationCanceledException)
        {
            await output.WriteLineAsync(new JsonObject { ["error"] = "Cancelled.", ["exitCode"] = Exit.Failed }.ToJsonString(Output)).ConfigureAwait(false);
            return Exit.Failed;
        }
        catch (Exception ex)
        {
            // Still one JSON document, not a crash's stack trace.
            AppLogger.For("AgentCommands").Error(ex, "{Command} failed", args[0]);
            await output.WriteLineAsync(new JsonObject { ["error"] = ex.Message, ["exitCode"] = Exit.Failed }.ToJsonString(Output)).ConfigureAwait(false);
            return Exit.Failed;
        }
    }

    private static async Task<JsonObject> DispatchAsync(string[] args, TextReader input, TextWriter progress, CancellationToken ct)
    {
        var command = args[0];
        var options = ParseOptions(args.Skip(1).ToArray(), command);
        if (!ServiceLocator.Config.IsLoaded)
            throw new Refused(Exit.Settings, ServiceLocator.Config.Refusal ?? "Backspace's settings couldn't be read (see the app log for why).");
        switch (command)
        {
            case "--status": return Status();
            case "--backups": return Backups();
            case "--history": return History(Find(options.Name));
            case "--snapshots":
            {
                var backup = Find(options.Name);
                await OpenSavedPasswordsAsync(input, mayCreate: false, ct).ConfigureAwait(false);
                return await SnapshotsAsync(backup, ct).ConfigureAwait(false);
            }
            case "--restore":
            {
                var backup = Find(options.Name);
                await OpenSavedPasswordsAsync(input, mayCreate: false, ct).ConfigureAwait(false);
                return await RestoreAsync(backup, options, ct).ConfigureAwait(false);
            }
            case "--add-destination":
            {
                var json = ReadJson(options.Name!);
                var (secrets, missing) = await OpenSavedPasswordsAsync(input, mayCreate: true, ct).ConfigureAwait(false);
                return await AddDestinationAsync(json, secrets, createSavedPasswords: missing, progress, ct).ConfigureAwait(false);
            }
            case "--add-backup": return AddBackup(ReadJson(options.Name!));
            default: throw new Refused(Exit.Usage, "Unknown command " + command + ".");
        }
    }

    // ---- arguments ----

    internal sealed record Options(string? Name, string? To, string? Snapshot, string? Source, IReadOnlyList<string> Paths, bool Overwrite);

    private static Options ParseOptions(string[] rest, string command)
    {
        string? name = null, to = null, snapshot = null, source = null;
        var paths = new List<string>();
        var overwrite = false;
        for (var i = 0; i < rest.Length; i++)
        {
            string Value() => i + 1 < rest.Length ? rest[++i] : throw new Refused(Exit.Usage, $"{rest[i]} needs a value.");
            switch (rest[i])
            {
                case "--to" when command == "--restore": to = Value(); break;
                case "--snapshot" when command == "--restore": snapshot = Value(); break;
                case "--source" when command == "--restore": source = Value(); break;
                case "--path" when command == "--restore": paths.Add(Value()); break;
                case "--overwrite" when command == "--restore": overwrite = true; break;
                default:
                    // The first plain value is the backup's name (or the file);
                    // a name may start with '-' only as that first value.
                    if (name is null && i == 0) { name = rest[i]; break; }
                    throw new Refused(Exit.Usage, $"Unexpected argument '{rest[i]}' for {command}. Run Backspace --help.");
            }
        }
        var needsName = command is not ("--status" or "--backups");
        if (needsName && string.IsNullOrWhiteSpace(name))
            throw new Refused(Exit.Usage, command is "--add-destination" or "--add-backup" ? $"{command} needs a JSON file." : $"{command} needs a backup's name.");
        if (!needsName && name is not null)
            throw new Refused(Exit.Usage, $"{command} takes no value.");
        if (command == "--restore" && string.IsNullOrWhiteSpace(to))
            throw new Refused(Exit.Usage, "--restore needs --to <folder>: where the files go.");
        return new(name, to, snapshot, source, paths, overwrite);
    }

    private static Backup Find(string? name)
        => ServiceLocator.Config.Current.Backups.FirstOrDefault(b => string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase))
           ?? throw new Refused(Exit.Usage, $"No backup named '{name}'. Backspace --backups lists them.");

    /// <summary>Opens Backspace's saved passwords as the window would, with
    /// what standard input gives: <c>vaultPassword</c> unlocks them on a
    /// computer that hasn't opened them yet, and when none exist yet
    /// (<paramref name="mayCreate"/>) the caller creates them with it, or
    /// without a password as the window allows. Standard input is read only when
    /// something may come from it.</summary>
    private static async Task<(JsonObject Secrets, bool Missing)> OpenSavedPasswordsAsync(TextReader input, bool mayCreate, CancellationToken ct)
    {
        var store = ServiceLocator.Secrets;
        var warning = await SecretsStartupWarning.CheckAsync(store).ConfigureAwait(false);
        if (warning is not null) throw new Refused(Exit.Credentials, "Backspace's saved passwords are unavailable. " + warning.Message);
        var state = store.Refresh();
        var secrets = mayCreate || state == VaultState.Locked
            ? await ReadSecretsAsync(input, mayCreate ? SecretNames : ["vaultPassword"], ct).ConfigureAwait(false)
            : new JsonObject();
        var vaultPassword = secrets["vaultPassword"]?.GetValue<string>();
        switch (state)
        {
            case VaultState.NoVault when mayCreate:
                return (secrets, true);
            case VaultState.Locked when vaultPassword is null:
                throw new Refused(Exit.Credentials, "Backspace's saved passwords haven't been opened on this computer yet. Give their password on standard input as {\"vaultPassword\": \"…\"}, or open Backspace once and enter it.");
            case VaultState.Locked:
                if (!store.TryUnlock(vaultPassword))
                    throw new Refused(Exit.Credentials, store.State == VaultState.Unreadable
                        ? "Backspace's saved passwords can't be read. " + store.LoadErrorMessage
                        : "That vaultPassword is not the saved passwords' password; nothing was changed.");
                break;
            case VaultState.Unreadable:
                throw new Refused(Exit.Credentials, "Backspace's saved passwords can't be read. " + store.LoadErrorMessage);
        }
        return (secrets, false);
    }

    // ---- reading ----

    /// <summary>The newest result of any of its checks, as Backup health has
    /// it: the settings only have restore checks run by the window (U463).</summary>
    internal static JsonObject? LastCheck(Backup backup, IReadOnlyList<RunRecord> history)
        => BackupCheckHistory.Entries(backup, history).FirstOrDefault() is not { } latest ? null
            : new JsonObject { ["utc"] = latest.When, ["passed"] = latest.Status == BackupRunStatus.Success, ["check"] = latest.Scope, ["summary"] = latest.Summary };

    private static JsonObject Status()
    {
        var config = ServiceLocator.Config.Current;
        var backups = new JsonArray();
        foreach (var b in config.Backups)
        {
            var history = ServiceLocator.Logs.LoadHistoryByBackupId(b.Id);
            var lastBackup = history.Where(r => r.Kind == RunKind.Backup && r.EndedUtc is not null).MaxBy(r => r.EndedUtc);
            var running = history.Where(r => RunLifecycle.StateOf(r) == RunState.Running).MaxBy(r => r.StartedUtc);
            backups.Add(new JsonObject
            {
                ["id"] = b.Id,
                ["name"] = b.Name,
                ["enabled"] = b.Enabled,
                ["sources"] = new JsonArray(b.SourcePaths.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray()),
                ["destinations"] = new JsonArray(b.Targets.Select(t => (JsonNode)JsonValue.Create(DestinationName(t.DestinationId))!).ToArray()),
                ["lastBackup"] = lastBackup is null ? null : Run(lastBackup),
                // The service's runs and checks are in the history only.
                ["lastSuccessUtc"] = RestorableRuns.SinceErase(b, history).Where(r => r.BackupId == b.Id && r.Complete).Select(r => r.EndedUtc)
                    .Append(RestorableRuns.SuccessInSettings(b, history)).Max(),
                ["lastCheck"] = LastCheck(b, history),
                ["runningSinceUtc"] = running?.StartedUtc,
                ["pausedUntilUtc"] = b.Schedule.PausedUntilUtc,
                ["schedule"] = Schedule(b),
            });
        }
        return new JsonObject
        {
            ["version"] = typeof(AgentCommands).Assembly.GetName().Version?.ToString(3),
            ["settingsFolder"] = AppPaths.ConfigRoot,
            ["backups"] = backups,
        };
    }

    private static string DestinationName(string id)
        => ServiceLocator.Config.Current.Destinations.FirstOrDefault(d => d.Id == id)?.Name ?? id;

    private static JsonObject Backups()
    {
        var config = ServiceLocator.Config.Current;
        var backups = new JsonArray(config.Backups.Select(b => (JsonNode)JsonSerializer.SerializeToNode(b, ConfigStore.Json)!).ToArray());
        var destinations = new JsonArray(config.Destinations.Select(d => (JsonNode)WithoutSecretReferences(d)).ToArray());
        return new JsonObject { ["backups"] = backups, ["destinations"] = destinations };
    }

    private static JsonObject WithoutSecretReferences(Destination d)
    {
        var node = JsonSerializer.SerializeToNode(d, ConfigStore.Json)!.AsObject();
        foreach (var key in node.Select(p => p.Key).Where(k => k.EndsWith("Ref", StringComparison.Ordinal)).ToList()) node.Remove(key);
        return node;
    }

    private static JsonObject History(Backup backup)
    {
        var runs = ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).OrderByDescending(r => r.StartedUtc).Take(200);
        return new JsonObject { ["backup"] = backup.Name, ["runs"] = new JsonArray(runs.Select(r => (JsonNode)Run(r)).ToArray()) };
    }

    private static JsonObject Run(RunRecord r) => new()
    {
        ["id"] = r.Id,
        ["kind"] = r.Kind.ToString(),
        ["status"] = r.Status.ToString(),
        ["automatic"] = r.TriggeredAutomatically,
        ["startedUtc"] = r.StartedUtc,
        ["endedUtc"] = r.EndedUtc,
        ["summary"] = r.Summary,
        ["filesNew"] = r.FilesNew,
        ["filesModified"] = r.FilesModified,
        ["bytesUploaded"] = r.BytesUploaded,
        ["warnings"] = r.Warnings.Count == 0 ? null : new JsonArray(r.Warnings.Select(w => (JsonNode)JsonValue.Create(w)!).ToArray()),
        ["errors"] = r.Errors.Count == 0 ? null : new JsonArray(r.Errors.Select(e => (JsonNode)JsonValue.Create(e)!).ToArray()),
    };

    private static async Task<JsonObject> SnapshotsAsync(Backup backup, CancellationToken ct)
    {
        var lists = new JsonArray();
        foreach (var source in backup.SourcePaths)
            foreach (var target in backup.Targets)
            {
                var destination = DestinationOf(target);
                var entry = new JsonObject { ["source"] = source, ["destination"] = destination.Name, ["storageName"] = target.StorageName };
                try
                {
                    var revisions = await ServiceLocator.Revisions.ListHistoryAsync(backup, source, destination, target.StorageName, ct).ConfigureAwait(false);
                    entry["snapshots"] = new JsonArray(revisions.Select(r => (JsonNode)new JsonObject
                    {
                        ["id"] = r.SnapshotId,
                        ["createdUtc"] = r.CreatedUtc,
                        ["files"] = r.FileCount,
                        ["bytes"] = r.TotalBytes,
                        ["computer"] = r.Hostname,
                    }).ToArray());
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    entry["error"] = ex.Message;
                }
                lists.Add(entry);
            }
        return new JsonObject { ["backup"] = backup.Name, ["lists"] = lists };
    }

    private static Destination DestinationOf(BackupTarget target)
        => ServiceLocator.Config.Current.Destinations.FirstOrDefault(d => d.Id == target.DestinationId)
           ?? throw new Refused(Exit.Settings, $"The backup names a destination that isn't in the settings ({target.DestinationId}).");

    // ---- restore ----

    private static async Task<JsonObject> RestoreAsync(Backup backup, Options options, CancellationToken ct)
    {
        var source = options.Source ?? (backup.SourcePaths.Count == 1 ? backup.SourcePaths[0]
            : throw new Refused(Exit.Usage, "This backup has several sources; choose one with --source: " + string.Join(", ", backup.SourcePaths)));
        source = backup.SourcePaths.FirstOrDefault(s => PathsEqual(s, source))
            ?? throw new Refused(Exit.Usage, $"'{source}' is not a source of {backup.Name}: " + string.Join(", ", backup.SourcePaths));
        var to = Path.GetFullPath(options.To!);
        // Never into what is backed up: restored files would mix with the
        // originals (the window asks first; a command doesn't).
        // A whole drive's backup may restore to a folder on that drive, as
        // in the window: everything there is inside it.
        foreach (var s in backup.SourcePaths)
            if (IsSameOrInside(s, to) || (Path.GetPathRoot(Path.GetFullPath(s)) != Path.GetFullPath(s) && IsSameOrInside(to, s)))
                throw new Refused(Exit.Usage, $"--to must be a folder outside the backup's sources ({s}).");
        if (Directory.Exists(to) && Directory.EnumerateFileSystemEntries(to).Any() && !options.Overwrite)
            throw new Refused(Exit.Usage, $"{to} is not empty. Choose an empty folder, or add --overwrite to replace files there with the backup's.");

        // The first destination holding the snapshot asked for, or the one with
        // the newest: a destination that has missed its last backups may be
        // listed first.
        Exception? last = null;
        // Said in the answer: the newest snapshot may be at one of them (U463).
        var unread = new JsonArray();
        var found = new List<(Destination Destination, string StorageName, RevisionSummary Revision)>();
        foreach (var target in backup.Targets)
        {
            var from = DestinationOf(target);
            IReadOnlyList<RevisionSummary> revisions;
            try { revisions = await ServiceLocator.Revisions.ListHistoryAsync(backup, source, from, target.StorageName, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) 
            {
                last = ex;
                unread.Add(new JsonObject { ["name"] = from.Name, ["error"] = ex.Message });
                continue;
            }
            var chosen = options.Snapshot is null or "latest"
                ? revisions.OrderByDescending(r => r.CreatedUtc).Cast<RevisionSummary?>().FirstOrDefault()
                : revisions.Cast<RevisionSummary?>().FirstOrDefault(r => r!.Value.SnapshotId is { } id
                    && id.StartsWith(options.Snapshot, StringComparison.OrdinalIgnoreCase) && options.Snapshot.Length >= 8);
            if (chosen is not { } one) continue;
            found.Add((from, target.StorageName, one));
            if (options.Snapshot is not (null or "latest")) break;
        }
        if (NewestOf(found) is { Destination: { } destination, StorageName: var storageName, Revision: var revision })
        {
            var outcome = await ServiceLocator.Restore.RunAsync(
                RestoreRequestFor(backup, source, destination, storageName, revision, options.Paths, to, options.Overwrite), ct).ConfigureAwait(false);
            var ok = outcome.TerminalStatus == RestoreTerminalStatus.Success;
            return new JsonObject
            {
                ["ok"] = ok,
                ["backup"] = backup.Name,
                ["source"] = source,
                ["destination"] = destination.Name,
                ["snapshot"] = revision.SnapshotId,
                ["snapshotCreatedUtc"] = revision.CreatedUtc,
                ["unreadDestinations"] = unread,
                ["to"] = to,
                ["status"] = outcome.TerminalStatus.ToString(),
                ["filesRestored"] = outcome.RestoredCount,
                ["filesFailed"] = outcome.FailedCount,
                ["bytesRestored"] = outcome.BytesRestored,
                ["error"] = outcome.ErrorMessage,
            };
        }
        throw new Refused(Exit.Failed, options.Snapshot is null or "latest"
            ? $"No snapshot of {source} was found at any destination of {backup.Name}." + (last is null ? "" : " " + last.Message)
            : $"No snapshot starting with '{options.Snapshot}' (give at least 8 characters of its id; Backspace --snapshots lists them)." + (last is null ? "" : " " + last.Message));
    }

    /// <summary>The newest snapshot; of those made within an hour of it, as
    /// one run makes them at each destination, the one listed first.</summary>
    internal static (Destination? Destination, string StorageName, RevisionSummary Revision) NewestOf(
        IReadOnlyList<(Destination Destination, string StorageName, RevisionSummary Revision)> found)
    {
        if (found.Count == 0) return default;
        var newest = found.Max(f => f.Revision.CreatedUtc);
        return found.First(f => newest - f.Revision.CreatedUtc < TimeSpan.FromHours(1));
    }

    /// <summary>A command restores only somewhere else than the backup's
    /// sources, so its files take the permissions of the folder they go to, as
    /// the window does there (U432: with the saved ones, the copy of C:\Users
    /// above the files kept C:\Users' permissions, the restore failed and an
    /// empty folder only an administrator can remove was left). A path in
    /// <c>--path</c> is inside the source: as the source names it
    /// (C:\Users\me\notes) or relative to it (Users/me/notes).</summary>
    internal static RestoreRequest RestoreRequestFor(Backup backup, string source, Destination destination, string storageName,
        RevisionSummary revision, IReadOnlyList<string> paths, string to, bool overwrite) => new()
    {
        Backup = backup,
        SourcePath = source,
        Destination = destination,
        StorageName = storageName,
        Revision = revision.Number,
        SnapshotId = revision.SnapshotId,
        IncludePatterns = paths.Count == 0 ? [""] : paths.Select(p => PathInSource(p, source)).ToArray(),
        TargetPath = to,
        Overwrite = overwrite,
        PreserveStructure = true,
        FolderPermissions = true,
    };

    internal static string PathInSource(string path, string source)
    {
        if (Path.IsPathFullyQualified(path) && IsSameOrInside(path, source))
            path = Path.GetRelativePath(Path.GetFullPath(source), Path.GetFullPath(path));
        // A drive's path can't be one inside the source (elsewhere, /letters
        // is still letters inside it).
        else if (OperatingSystem.IsWindows() && Path.IsPathFullyQualified(path))
            throw new Refused(Exit.Usage, $"--path {path} is not inside the source {source}.");
        if (path == ".") path = "";
        return SnapshotPaths.Slashes(path).Trim('/');
    }

    private static bool PathsEqual(string a, string b)
        => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            DownloadsRelocation.PathComparison);

    /// <summary>A whole drive (C:\\ or /) already ends in its separator: with a
    /// second one nothing was inside it, and a full --path was refused (U432).</summary>
    private static bool IsSameOrInside(string path, string folder)
    {
        static string WithSeparator(string full) => Path.EndsInDirectorySeparator(full) ? full : full + Path.DirectorySeparatorChar;
        var p = WithSeparator(Path.GetFullPath(path));
        var f = WithSeparator(Path.GetFullPath(folder));
        return p.StartsWith(f, DownloadsRelocation.PathComparison);
    }

    // ---- adding ----

    private static JsonObject ReadJson(string file)
    {
        string text;
        try { text = File.ReadAllText(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new Refused(Exit.Usage, $"Can't read {file}: {ex.Message}"); }
        // Saved in Windows' own code page, its accents became other characters
        // in the names and paths, as a success (U463).
        if (text.Contains('\uFFFD')) throw new Refused(Exit.Rejected, $"{file} isn't UTF-8, so its accents would be saved as other characters. Save it as UTF-8.");
        try { return JsonNode.Parse(text) as JsonObject ?? throw new Refused(Exit.Rejected, $"{file} must hold one JSON object."); }
        catch (JsonException ex) { throw new Refused(Exit.Rejected, $"{file} is not valid JSON: {ex.Message}"); }
    }

    /// <summary>Passwords and keys, as one JSON object on standard input
    /// (<c>{"storagePassword": …}</c>), so they never appear in a command
    /// line or a file. Empty when nothing is piped in.</summary>
    private static async Task<JsonObject> ReadSecretsAsync(TextReader input, IReadOnlyCollection<string> allowed, CancellationToken ct)
    {
        // A caller that leaves standard input open would otherwise wait
        // forever: say so instead. (Standard input reads synchronously even
        // when asked to read asynchronously, hence the thread.)
        var reading = Task.Run(input.ReadToEnd, CancellationToken.None);
        if (await Task.WhenAny(reading, Task.Delay(SecretsWait, ct)).ConfigureAwait(false) != reading)
            throw new Refused(Exit.Usage, "Standard input stayed open. Send the passwords and close it (echo '{\"storagePassword\": \"…\"}' | Backspace --add-destination …), or give it nothing (< /dev/null, or < NUL on Windows).");
        var text = await reading.ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
        // Command Prompt sends an accent in its own code page: the storage got
        // a password nobody knows, as a success (review, 29 December 2026, U463).
        if (text.Contains('\uFFFD'))
            throw new Refused(Exit.Rejected, "Standard input isn't UTF-8, so a password with an accent would be saved as another one. Write the accents as in JSON (\\u00e9 for é), or send UTF-8.");
        JsonObject secrets;
        try { secrets = JsonNode.Parse(text) as JsonObject ?? throw new Refused(Exit.Rejected, "Standard input must hold one JSON object with the passwords."); }
        catch (JsonException) { throw new Refused(Exit.Rejected, "Standard input is not valid JSON (it must hold one object with the passwords)."); }
        foreach (var (key, value) in secrets)
        {
            if (!allowed.Contains(key)) throw new Refused(Exit.Rejected, $"Unknown password '{key}' on standard input. Known here: {string.Join(", ", allowed)}.");
            if (value is not JsonValue v || v.GetValueKind() != JsonValueKind.String) throw new Refused(Exit.Rejected, $"'{key}' on standard input must be a string.");
        }
        return secrets;
    }

    private static readonly TimeSpan SecretsWait = TimeSpan.FromSeconds(10);

    private static readonly string[] SecretNames = ["storagePassword", "networkPassword", "s3AccessKey", "s3SecretKey", "vaultPassword"];

    private static async Task<JsonObject> AddDestinationAsync(JsonObject json, JsonObject secrets, bool createSavedPasswords, TextWriter progress, CancellationToken ct)
    {
        if (json.Any(p => p.Key.EndsWith("Ref", StringComparison.OrdinalIgnoreCase) || p.Key.Equals("id", StringComparison.OrdinalIgnoreCase) || SecretNames.Contains(p.Key, StringComparer.OrdinalIgnoreCase)))
            throw new Refused(Exit.Rejected, "Leave out id, *Ref fields and passwords: Backspace sets the id, and passwords come on standard input as {\"storagePassword\": \"…\"}.");
        Destination d;
        try { d = json.Deserialize<Destination>(ConfigStore.Json) ?? throw new Refused(Exit.Rejected, "Empty destination."); }
        catch (JsonException ex) { throw new Refused(Exit.Rejected, "The destination JSON doesn't fit: " + ex.Message); }
        if (d.UnknownSettings is { Count: > 0 } unknown)
            throw new Refused(Exit.Rejected, "Unknown fields: " + string.Join(", ", unknown.Keys) + ". Backspace --backups shows the fields destinations have.");
        d.Id = Guid.NewGuid().ToString("N");
        if (string.IsNullOrWhiteSpace(d.Name)) throw new Refused(Exit.Rejected, "name is required.");
        if (ServiceLocator.Config.Current.Destinations.Any(x => string.Equals(x.Name.Trim(), d.Name.Trim(), StringComparison.OrdinalIgnoreCase)))
            throw new Refused(Exit.Rejected, $"A destination named '{d.Name}' already exists.");
        switch (d.Kind)
        {
            case DestinationKind.LocalFolder or DestinationKind.ExternalDrive or DestinationKind.NetworkShare:
                if (string.IsNullOrWhiteSpace(d.PathOrSubpath) || !Path.IsPathFullyQualified(d.PathOrSubpath))
                    throw new Refused(Exit.Rejected, "pathOrSubpath must be a full path to the folder the backups go in.");
                break;
            case DestinationKind.S3Compatible:
                if (string.IsNullOrWhiteSpace(d.S3Endpoint) || string.IsNullOrWhiteSpace(d.S3Bucket))
                    throw new Refused(Exit.Rejected, "s3Endpoint and s3Bucket are required.");
                // http sends everything unencrypted: only when asked for by name (U438).
                if (Destination.IsPlainHttp(d.S3Endpoint) && !d.S3PlainHttp)
                    throw new Refused(Exit.Rejected, "s3Endpoint starts with http://, which isn't encrypted. Use https, or add \"s3PlainHttp\": true for a server on your own network.");
                d.S3PlainHttp = Destination.IsPlainHttp(d.S3Endpoint);
                if (!secrets.ContainsKey("s3AccessKey") || !secrets.ContainsKey("s3SecretKey"))
                    throw new Refused(Exit.Rejected, "An S3 destination needs s3AccessKey and s3SecretKey on standard input.");
                break;
            case DestinationKind.DropboxFullAccess or DestinationKind.OneDriveBusiness:
                throw new Refused(Exit.Rejected, $"{d.Kind} destinations aren't supported yet.");
            case DestinationKind.DropboxAppScoped or DestinationKind.GoogleDrive or DestinationKind.OneDrivePersonal:
                break;
            default:
                throw new Refused(Exit.Rejected, $"Unknown destination kind {d.Kind}.");
        }
        // Cloud: the person signs in; the address goes to whoever runs this (U195).
        // Saved passwords that can't take the sign-in are said before it, not after.
        if (d.NeedsOAuth && !createSavedPasswords) ServiceLocator.Secrets.RequireWritable();
        var token = d.NeedsOAuth ? await SignInAsync(d, progress, ct).ConfigureAwait(false) : null;
        if (d.Kind != DestinationKind.ExternalDrive) { d.ExpectedDriveLetter = null; d.ExpectedVolumeLabel = null; }
        d.CreatedUtc = DateTime.UtcNow;
        d.Encrypted = d.Encrypted || secrets.ContainsKey("storagePassword") || !json.ContainsKey("encrypted");
        string? generated = null;
        var store = ServiceLocator.Secrets;
        // Only now, once the destination is accepted: a refusal saves nothing.
        var vaultPassword = secrets["vaultPassword"]?.GetValue<string>();
        if (createSavedPasswords) store.Create(vaultPassword ?? "");
        store.RequireWritable();
        if (d.Encrypted)
        {
            var password = secrets["storagePassword"]?.GetValue<string>();
            if (string.IsNullOrEmpty(password)) password = generated = ViewModels.DestinationEditorViewModel.NewStoragePassword();
            d.StoragePasswordRef = $"dest:{d.Id}:storagepw";
            store.Set(d.StoragePasswordRef, password);
        }
        if (secrets["networkPassword"]?.GetValue<string>() is { Length: > 0 } network)
        { d.NetworkPasswordRef = $"dest:{d.Id}:netpw"; store.Set(d.NetworkPasswordRef, network); }
        if (secrets["s3AccessKey"]?.GetValue<string>() is { Length: > 0 } access)
        { d.S3AccessKeyRef = $"dest:{d.Id}:s3ak"; store.Set(d.S3AccessKeyRef, access.Trim()); }
        if (secrets["s3SecretKey"]?.GetValue<string>() is { Length: > 0 } secret)
        { d.S3SecretKeyRef = $"dest:{d.Id}:s3sk"; store.Set(d.S3SecretKeyRef, secret.Trim()); }
        if (token is not null)
        { d.OAuthTokenRef = $"dest:{d.Id}:oauth"; store.Set(d.OAuthTokenRef, token); }
        ServiceLocator.Config.Update(c => c.Destinations.Add(d));
        var result = new JsonObject { ["added"] = WithoutSecretReferences(d) };
        if (createSavedPasswords)
            result["savedPasswords"] = vaultPassword is null
                ? "Created, without a password of their own (Settings in Backspace can add one)."
                : "Created, with the vaultPassword given: another computer asks for it.";
        // Shown once, as the window does: it can't be recovered later.
        if (generated is not null)
            result["generatedStoragePassword"] = generated;
        return result;
    }

    /// <summary>How long a cloud sign-in may take, as in the window.</summary>
    internal static int SignInSeconds = 300;

    private static readonly JsonSerializerOptions OneLine = new(Output) { WriteIndented = false };

    /// <summary>Tests: the token exchange and the account checks.</summary>
    internal static System.Net.Http.HttpClient? SignInHttp;

    /// <summary>The cloud sign-in: its address is written to
    /// <paramref name="progress"/> (standard error) as one JSON line, for the
    /// program running this to open or show; nothing opens a browser. It
    /// returns to this computer (127.0.0.1), so the browser must be on it.
    /// The account is then checked as the window checks it.</summary>
    private static async Task<string> SignInAsync(Destination d, TextWriter progress, CancellationToken ct)
    {
        OAuth.IOAuthProvider? provider;
        try { provider = OAuth.OAuthProviderFactory.For(d.Kind, ServiceLocator.Config.Current, ServiceLocator.Secrets.Get); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { throw new Refused(Exit.Credentials, "The saved cloud app credentials could not be read: " + ex.Message); }
        if (provider is null) throw new Refused(Exit.Rejected, $"Signing in to {d.Kind} isn't available in this copy: add it in the Backspace window.");
        using var own = SignInHttp is null ? new System.Net.Http.HttpClient() : null;
        var http = SignInHttp ?? own!;
        var flow = new OAuth.OAuthFlowCoordinator(http, url =>
        {
            progress.WriteLine(new JsonObject
            {
                ["signInUrl"] = url,
                ["waitingSeconds"] = SignInSeconds,
                ["message"] = "Open this address in a browser on this computer and sign in: the sign-in comes back to Backspace here.",
            }.ToJsonString(OneLine));
            progress.Flush();
        }) { TimeoutSeconds = SignInSeconds };
        var result = await flow.RunAsync(provider, ct).ConfigureAwait(false);
        if (!result.Succeeded || result.TokenJson is not { } token)
            throw new Refused(Exit.Failed, result.TimedOut
                ? $"Nobody signed in within {(SignInSeconds >= 120 ? $"{SignInSeconds / 60} minutes" : $"{SignInSeconds} seconds")}. Run the command again for a new sign-in address."
                : "The sign-in didn't finish: " + result.Message);
        try
        {
            if (OAuth.CloudFolderAccess.AppliesTo(d.Kind))
            {
                using var grant = JsonDocument.Parse(token);
                OAuth.CloudFolderAccess.RequireScope(grant.RootElement, d.Kind);
                d.CloudAppFolderOnly = true;
            }
            if (d.Kind == DestinationKind.OneDrivePersonal)
            {
                var drive = await new OAuth.OneDriveDiscovery().DiscoverAsync(token, ct).ConfigureAwait(false);
                if (drive.DriveType != "personal")
                    throw new Refused(Exit.Rejected, "Use a personal Microsoft account. OneDrive for work or school is not supported yet.");
                d.OneDriveDriveId = drive.Id; d.OneDriveDriveType = drive.DriveType; d.OneDriveAppFolderId = drive.AppFolderId;
            }
            if (OAuth.CloudAccountIdentity.AppliesTo(d.Kind)
                && await new OAuth.CloudAccountIdentity().FindAsync(d.Kind, token, ct).ConfigureAwait(false) is { } account)
            { d.CloudAccountId = account.Id; d.CloudAccountEmail = account.Email; }
            if (d.Kind == DestinationKind.DropboxAppScoped && await ServiceLocator.DropboxProbe.HealthCheckAsync(token, ct).ConfigureAwait(false) is { Healthy: false } probe)
                throw new Refused(Exit.Failed, probe.Message);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException or System.Net.Http.HttpRequestException)
        { throw new Refused(Exit.Failed, "The account couldn't be checked: " + ex.Message); }
        d.LastTokenValidatedUtc = DateTime.UtcNow;
        return token;
    }

    private static JsonObject AddBackup(JsonObject json)
    {
        if (json.Any(p => p.Key.Equals("id", StringComparison.OrdinalIgnoreCase)))
            throw new Refused(Exit.Rejected, "Leave out id: Backspace sets it.");
        Backup b;
        try { b = json.Deserialize<Backup>(ConfigStore.Json) ?? throw new Refused(Exit.Rejected, "Empty backup."); }
        catch (JsonException ex) { throw new Refused(Exit.Rejected, "The backup JSON doesn't fit: " + ex.Message); }
        if (b.UnknownSettings is { Count: > 0 } unknown)
            throw new Refused(Exit.Rejected, "Unknown fields: " + string.Join(", ", unknown.Keys) + ". Backspace --backups shows the fields backups have.");
        b.Id = Guid.NewGuid().ToString("N");
        var config = ServiceLocator.Config.Current;
        if (string.IsNullOrWhiteSpace(b.Name)) throw new Refused(Exit.Rejected, "name is required.");
        if (config.Backups.Any(x => string.Equals(x.Name.Trim(), b.Name.Trim(), StringComparison.OrdinalIgnoreCase)))
            throw new Refused(Exit.Rejected, $"A backup named '{b.Name}' already exists.");
        if (b.SourcePaths.Count == 0) throw new Refused(Exit.Rejected, "sourcePaths needs at least one folder.");
        foreach (var s in b.SourcePaths)
            if (!Path.IsPathFullyQualified(s) || !Directory.Exists(s)) throw new Refused(Exit.Rejected, $"Source '{s}' is not an existing folder (give its full path).");
        if (b.Targets.Count == 0) throw new Refused(Exit.Rejected, "targets needs at least one {\"destinationId\": …} (Backspace --backups lists the destinations).");
        foreach (var t in b.Targets)
        {
            var destination = config.Destinations.FirstOrDefault(d => d.Id == t.DestinationId || string.Equals(d.Name, t.DestinationId, StringComparison.OrdinalIgnoreCase))
                ?? throw new Refused(Exit.Rejected, $"No destination '{t.DestinationId}' (give its id or name).");
            t.DestinationId = destination.Id;
            if (!json["targets"]!.AsArray().Any(n => n?["storageName"] is not null))
                t.StorageName = ViewModels.OnboardingViewModel.StorageNameForDestination(destination);
        }
        // What a backup made in the window starts with: the recommended
        // exclusions, unless the JSON gave its own rules.
        if (!json.ContainsKey("filtersText"))
            b.FiltersText = ViewModels.OnboardingViewModel.EasyFilters(b, skipJunk: true);
        b.CreatedUtc = DateTime.UtcNow;
        b.LastRunStatus = BackupRunStatus.NeverRun;
        b.LastSuccessUtc = null;
        ServiceLocator.Config.Update(c => c.Backups.Add(b));
        // Its schedule, set up as the window does when it saves one, and
        // what runs it: the background service, or Backspace while it's open.
        JsonObject schedule;
        try
        {
            ServiceLocator.Scheduler.UpsertTask(b, ExePath);
            schedule = Schedule(b);
        }
        catch (ChangesNeedApprovalException ex)
        {
            schedule = new JsonObject { ["state"] = nameof(ScheduleReadiness.Attention), ["detail"] = "Waits for approval: open Backspace and approve the change. " + ex.Message };
        }
        catch (Exception ex)
        {
            schedule = new JsonObject { ["state"] = nameof(ScheduleReadiness.Attention), ["detail"] = "Not set up: " + ex.Message + " It can still be run with --run; opening Backspace sets it up again." };
        }
        return new JsonObject { ["added"] = JsonSerializer.SerializeToNode(b, ConfigStore.Json), ["schedule"] = schedule };
    }

    private static string ExePath => Environment.ProcessPath ?? typeof(AgentCommands).Assembly.Location;

    /// <summary>Whether the backup will run on schedule, as Backspace's tray
    /// reads it (<c>Ready</c>, <c>Off</c>, <c>Paused</c>, <c>Attention</c>).</summary>
    private static JsonObject Schedule(Backup b)
    {
        if (!b.Enabled)
            return new JsonObject { ["state"] = nameof(ScheduleReadiness.Off), ["detail"] = "Automatic backups are off for this backup: it runs only when started." };
        if (b.Schedule.PausedUntilUtc is { } until && until > DateTime.UtcNow)
            return new JsonObject { ["state"] = nameof(ScheduleReadiness.Paused), ["detail"] = "Paused until " + until.ToString("u", System.Globalization.CultureInfo.InvariantCulture) + "." };
        try
        {
            var check = ServiceLocator.Scheduler.InspectBackup(b, ExePath);
            return new JsonObject { ["state"] = check.State.ToString(), ["detail"] = check.Detail };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new JsonObject { ["state"] = nameof(ScheduleReadiness.Unknown), ["detail"] = ex.Message };
        }
    }
}
