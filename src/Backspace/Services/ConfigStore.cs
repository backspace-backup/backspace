using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Cryptography;
using System.Text;
using Backspace.Models;
using Serilog;

namespace Backspace.Services;

/// <summary>
/// Loads and saves config.json. Every writer holds a shared file lock across
/// reading the latest state, applying a mutation and atomically replacing it.
/// The window, the background service and command-line runs keep each other's edits.
/// </summary>
public sealed class ConfigStore
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static ILogger _log => AppLogger.For<ConfigStore>();
    private readonly object _gate = new();
    // Writers (and Load) queue here; _gate is held only briefly, so reading
    // the settings never waits for a file another program holds (U135).
    // Lock order: _writeGate, then _gate or the settings file lock.
    private readonly object _writeGate = new();
    private readonly string _path = AppPaths.ConfigFile;
    private AppConfig _current = new();
    private byte[]? _lastKnownFileHash;
    /// <summary>Prevents recursive Changed broadcasts when a subscriber saves
    /// another change. The outer save is already committed before notification.</summary>
    [ThreadStatic] private static int _updateDepth;

    /// <summary>True once <see cref="Load"/> has either deserialised
    /// an existing config or persisted a fresh-defaults file. False
    /// while Load is still racing a transient IO error — Update +
    /// Save refuse to write in that state so an unread on-disk
    /// config never gets overwritten with the empty default
    /// AppConfig that was field-initialised at construction.</summary>
    private bool _loaded;

    /// <summary>True once <see cref="Load"/> has either deserialised
    /// an existing config or written fresh defaults. False if Load
    /// hit a transient IO error or a permission denial — callers
    /// in the headless run path should treat that case as an
    /// "abort + non-zero exit" rather than "no backups configured"
    /// to avoid a silent scheduled-task miss.</summary>
    public bool IsLoaded { get { lock (_gate) return _loaded; } }

    /// <summary>
    /// CAUTION: returns a live reference to the in-memory <see cref="AppConfig"/>,
    /// NOT a snapshot. Reads of immutable fields (strings, enums, scalars)
    /// are safe; reading collections is safe under the assumption that
    /// no caller mutates them outside <see cref="Update"/>. Mutating any
    /// field on the returned object directly is a bug — those changes
    /// would not be saved to disk and would race with concurrent
    /// <see cref="Update"/> calls. Always go through <see cref="Update"/>
    /// for writes.
    /// </summary>
    public AppConfig Current
    {
        get { lock (_gate) return _current; }
    }

    public event EventHandler? Changed;

    /// <summary>Why the settings file was not loaded, in words, when this
    /// version can't use its format (U378): saved by a newer Backspace, or by
    /// one too old to update. Null otherwise. Nothing is written meanwhile.</summary>
    public string? Refusal { get; private set; }

    public void Load()
    {
        AppPaths.EnsureAll();
        bool changed = false;
        lock (_writeGate)
        lock (_gate)
        {
            using var transaction = StateFileLock.Acquire(_path);
            _loaded = false;
            if (!File.Exists(_path))
            {
                if (File.Exists(_path + ".bak"))
                {
                    _log.Error("Settings file is missing but its backup remains at {Path}. Refusing to create empty settings", _path + ".bak");
                    // Without a reason, the window opened as if Backspace were
                    // new, and nothing ran (review, 28 December 2026, U463).
                    Refusal = $"The settings file is missing, but the copy of its previous save is there. If this folder is still being copied or synced, wait until it is complete, then open Backspace again. "
                        + $"Otherwise, rename {Path.GetFileName(_path)}.bak to {Path.GetFileName(_path)} in {Path.GetDirectoryName(_path)} and open Backspace again: it holds your settings as they were one save earlier. Nothing was changed.";
                    return;
                }
                _log.Information("No config file at {Path} — initializing defaults", _path);
                _current = new AppConfig();
                // Set _loaded BEFORE Save_NoLock so the guard inside
                // doesn't refuse the legitimate first-run write.
                _loaded = true;
                Save_NoLock();
                changed = true;
            }
            else
            {
                try
                {
                    // FileShare.ReadWrite | Delete so a concurrent atomic
                    // Save_NoLock (write-tmp + File.Replace) in another
                    // process or thread doesn't surface as a sharing
                    // violation that the catch below would misreport as
                    // "Corrupt config file" — and then overwrite it.
                    // Another program holding it (Dropbox, a virus scanner) is
                    // waited out, as long as it takes (U135): a lock used to
                    // leave the settings unloaded, so a backup refused to start.
                    var bytes = FileAccessRetry.Get(() =>
                    {
                        using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var ms = new MemoryStream();
                        fs.CopyTo(ms);
                        return ms.ToArray();
                    }, _path);
                    // Settings of another format (U378): a newer one, or one this
                    // version can't update or understand, is refused and left as
                    // it is; an older one is copied, then brought up to date.
                    AppConfig loaded; int format;
                    // The runs' results are kept beside the settings (U424).
                    var runState = RunStateFile.Read(_path);
                    bool heldRuns;
                    try { (loaded, format) = SettingsMigrations.Read(RunStateFile.Merge(Encoding.UTF8.GetString(bytes), runState, out heldRuns), Json); }
                    catch (SettingsMigrations.RefusedException refused)
                    {
                        Refusal = refused.Message;
                        _log.Error(refused.InnerException, "Settings not loaded (this version reads formats {Oldest} to {Current}): {Why}", SettingsMigrations.Oldest, SettingsMigrations.Current, refused.Message);
                        return;
                    }
                    Refusal = null;
                    var newFormat = format < SettingsMigrations.Current;
                    if (newFormat)
                    {
                        var copy = SettingsMigrations.KeepCopy(_path, format);
                        _log.Information("Settings updated from format {From} to {To}; the copy from before is {Copy}", format, SettingsMigrations.Current, copy);
                    }
                    _current = loaded;
                    _lastKnownFileHash = RunStateFile.Hash(bytes, runState);
                    _log.Information(
                        "Loaded config: {BackupCount} backup(s), {DestCount} destination(s)",
                        _current.Backups.Count, _current.Destinations.Count);
                    _loaded = true;
                    changed = true;

                    // One-shot migration from pre-matrix Notification +
                    // Mail event toggles. Each model returns true when
                    // it consumed a legacy field; persist immediately
                    // so the next load deserializes the canonical shape.
                    var migrated = MigrateLegacyNotificationModel(_current);
                    // Texts written before U165 get the Essentials group, and
                    // backups that take updated recommendations automatically
                    // get them, before any run reads the rules.
                    var updated = RecommendedFilters.UpdateStored(_current);
                    if (updated.Count > 0)
                        _log.Information("Updated the recommended exclusions of {Backups}", string.Join(", ", updated));
                    // Runs saved in the settings, by an older version: moved
                    // beside them (U424).
                    if (newFormat || migrated || updated.Count > 0 || heldRuns)
                    {
                        try { Save_NoLock(); }
                        catch (Exception ex) { _log.Warning(ex, "Persisting a settings conversion failed (will retry next save)"); }
                    }
                }
                catch (JsonException ex)
                {
                    // Never crash on a bad config — preserve it for forensics, start fresh.
                    var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N");
                    var backup = _path + $".broken.{stamp}";
                    // Recovery may replace a corrupt file only AFTER preserving
                    // the original. A failed copy must never authorize data loss.
                    FileAccessRetry.Run(() => File.Copy(_path, backup, overwrite: false), _path);
                    // The previous save's copy (.bak) holds the last good
                    // settings: use it before starting empty. Starting empty
                    // replaced that .bak with the broken file, so every
                    // setting was lost (review, 30 November 2026).
                    AppConfig? previous;
                    try { previous = ReadBackupSettings(); }
                    catch (SettingsMigrations.RefusedException refused)
                    {
                        // The copy is from a version this one can't use: nothing is
                        // replaced, the copy included (U378 audit).
                        Refusal = "The settings file is damaged, and the copy of its previous save can't be used either: " + refused.Message;
                        _log.Error(ex, "Corrupt config file — preserved at {Backup}; its previous copy is refused: {Why}", backup, refused.Message);
                        return;
                    }
                    if (previous is not null)
                        _log.Error(ex, "Corrupt config file — preserved at {Backup}, restored the previous save's copy", backup);
                    else
                        _log.Error(ex, "Corrupt config file — preserved at {Backup}, starting fresh", backup);
                    _current = previous ?? new AppConfig();
                    // _loaded BEFORE Save so the guard doesn't block
                    // the fresh-defaults write after corruption recovery.
                    _loaded = true;
                    Save_NoLock();
                    changed = true;
                }
                catch (IOException ex)
                {
                    // Transient IO (sharing violation from a concurrent
                    // rewrite, antivirus-held file, etc.) — keep the
                    // previous in-memory state and try again next time.
                    // Crucially, do NOT overwrite the on-disk config —
                    // that would discard the user's data on a transient
                    // blip. _loaded stays false so Update + Save refuse
                    // to write until a successful Load.
                    _log.Warning(ex, "Couldn't read config file (transient IO); keeping in-memory state");
                    Refusal = Unreadable(ex);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
                {
                    // Locked-down corp Windows ACLs, AV-quarantined
                    // config — neither warrants a startup crash.
                    // Keep in-memory defaults, log the cause, and
                    // refuse to write until the next launch (when the
                    // user has presumably fixed the permissions /
                    // restored the file from AV quarantine).
                    //
                    // PathTooLongException is NOT in this clause —
                    // it's a sibling of IOException in .NET 6+ so the
                    // earlier `catch (IOException)` handles it
                    // already. Listing it here was dead code.
                    _log.Error(ex, "Permission issue reading config file; running with defaults until next launch");
                    Refusal = Unreadable(ex);
                }
            }
        }
        if (changed) RaiseChanged();
    }

    private string Unreadable(Exception ex)
        => $"The settings file {_path} is there but could not be read: {ex.Message} Nothing was changed, and no backup runs until it can be read. Open Backspace again once it can.";

    /// <summary>The settings in the previous save's copy (.bak), or null when
    /// there is none or it can't be read either.</summary>
    private AppConfig? ReadBackupSettings()
    {
        var bak = _path + ".bak";
        try
        {
            if (!File.Exists(bak)) return null;
            var text = FileAccessRetry.Get(() =>
            {
                using var fs = new FileStream(bak, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new StreamReader(fs);
                return sr.ReadToEnd();
            }, bak);
            // Brought up to date like the settings themselves; one this version
            // can't use is not restored (U378 audit).
            return SettingsMigrations.Read(RunStateFile.Merge(text, RunStateFile.Read(_path), out _), Json).Config;
        }
        catch (SettingsMigrations.RefusedException) { throw; }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _log.Warning(ex, "The previous save's copy of the settings can't be read either: {Path}", bak);
            return null;
        }
    }

    private (DateTime, long, DateTime, long) _seenFiles;

    /// <summary>The settings another Backspace process saved since the last
    /// look, read before the schedule is worked out (U463): the macOS and Linux
    /// background service kept the schedule it had started with, so a new
    /// backup didn't run and one turned off did. The files' dates and sizes
    /// are looked at first, so a look every minute reads nothing.</summary>
    internal void ReadWhatOthersSaved(CancellationToken ct)
    {
        try
        {
            static (DateTime, long) Stamp(string path) => new FileInfo(path) is { Exists: true } file ? (file.LastWriteTimeUtc, file.Length) : default;
            var ((a, b), (c, d)) = (Stamp(_path), Stamp(RunStateFile.PathBeside(_path)));
            if ((a, b, c, d) == _seenFiles) return;
            ReloadIfChangedAsync(ct).GetAwaiter().GetResult();
            _seenFiles = (a, b, c, d);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or OperationCanceledException)
        { _log.Debug(ex, "The settings could not be read again; the schedule keeps the ones it has"); }
    }

    /// <summary>Refreshes externally written state on demand without polling or
    /// blocking the UI. Unchanged content emits no event. Failed reads retain the
    /// last known-good snapshot and can be retried on the next activation.</summary>
    public Task<bool> ReloadIfChangedAsync(CancellationToken ct = default) => Task.Run(() =>
    {
        bool changed;
        // Read outside _gate: waiting for another program to let go of the file
        // (U135) must not block everything else that reads the settings. A save
        // by this process meanwhile wins: its hash changes, and this read is
        // dropped instead of bringing back older settings.
        byte[]? known;
        lock (_gate) known = _lastKnownFileHash;
        byte[] bytes;
        string? runState;
        using (StateFileLock.Acquire(_path))
        {
            bytes = FileAccessRetry.Get(() => File.ReadAllBytes(_path), _path, ct: ct);
            runState = RunStateFile.Read(_path);
        }
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(known, _lastKnownFileHash)) return false;
            var hash = RunStateFile.Hash(bytes, runState);
            if (_loaded && _lastKnownFileHash is not null && hash.AsSpan().SequenceEqual(_lastKnownFileHash))
                return false;
            // Saved meanwhile by another version (U378): a format this one can't
            // use is left alone, and said (Refusal); saves are refused meanwhile
            // (ReadCurrentFile). An older one is read as brought up to date.
            AppConfig latest;
            try { latest = SettingsMigrations.Read(RunStateFile.Merge(Encoding.UTF8.GetString(bytes), runState, out _), Json).Config; }
            catch (SettingsMigrations.RefusedException refused)
            {
                if (Refusal != refused.Message) _log.Error("Settings changed on disk were not reread: {Why}", refused.Message);
                Refusal = refused.Message;
                return false;
            }
            Refusal = null;
            MigrateLegacyNotificationModel(latest);
            ct.ThrowIfCancellationRequested();
            _current = latest;
            _loaded = true;
            _lastKnownFileHash = hash;
            changed = true;
        }
        if (changed) RaiseChanged();
        return changed;
    }, ct);

    /// <summary>
    /// Fold the pre-matrix notification + per-event email toggles into
    /// the new <see cref="NotificationChannels"/>-keyed model. Two
    /// migrations happen in lock-step here:
    ///
    ///   1. NotificationSettings.MigrateLegacy() consumes the flat
    ///      ToastsEnabled / PlaySound / BypassDnd-on-* fields.
    ///   2. MailSettings.OnSuccess / OnFailure / OnSkip flow into
    ///      NotificationSettings.OnSuccess|OnSkipped|OnFailure.Email,
    ///      then the legacy mail fields are nulled out so they stop
    ///      being persisted (DefaultIgnoreCondition=WhenWritingNull
    ///      drops nulls from the JSON output).
    ///
    /// Returns true if either migration touched the config — caller
    /// persists immediately so the on-disk shape converges.
    /// </summary>
    private static bool MigrateLegacyNotificationModel(AppConfig cfg)
    {
        var notif = cfg.Notifications.MigrateLegacy();

        bool mail = false;
        var m = cfg.Mail;
        if (m.OnSuccess.HasValue) { cfg.Notifications.OnSuccess.Email = m.OnSuccess.Value; m.OnSuccess = null; mail = true; }
        if (m.OnFailure.HasValue) { cfg.Notifications.OnFailure.Email = m.OnFailure.Value; m.OnFailure = null; mail = true; }
        if (m.OnSkip.HasValue)    { cfg.Notifications.OnSkipped.Email = m.OnSkip.Value;    m.OnSkip    = null; mail = true; }

        if (notif || mail)
            _log.Information("Migrated notification model to per-event channels (notif={Notif}, mail={Mail})", notif, mail);
        return notif || mail;
    }

    /// <summary>
    /// Read-modify-save under the mutex. The callback receives a mutable reference
    /// to the live config; changes are saved atomically on return.
    /// Re-entrant: a Changed-handler that calls Update again is fine; only
    /// the OUTERMOST Update raises Changed (the inner already
    /// represented the latest state, and the outer's mutator has
    /// already completed by the time the handler ran).
    /// </summary>
    public void Update(Action<AppConfig> mutate)
    {
        _updateDepth++;
        try
        {
            MutateAndSave(mutate);
            if (_updateDepth == 1) RaiseChanged();
        }
        finally { _updateDepth--; }
    }

    // ---- Saves asked for by the window (U433, U438) ----
    // Saving reads and writes several files, each flushed to the disk. On a
    // busy computer that took 9 to 15 s, and the window stood still meanwhile
    // (owner's log, 20 December 2026). The window's saves run on another
    // thread, one after the other in the order asked.
    private readonly object _queueGate = new();
    private Task _queued = Task.CompletedTask;

    /// <summary><see cref="Update"/> for the window's thread: the files are
    /// written on another one. Completes once saved, and raises
    /// <see cref="Changed"/> back on the caller's thread; throws what Update
    /// would. <paramref name="mutate"/> runs on the other thread: it must not
    /// read or change anything the window shows.</summary>
    public async Task UpdateAsync(Action<AppConfig> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        await Queue(() => MutateAndSave(mutate));
        _updateDepth++;
        try { if (_updateDepth == 1) RaiseChanged(); }
        finally { _updateDepth--; }
    }

    private Task Queue(Action save)
    {
        lock (_queueGate)
            return _queued = _queued.ContinueWith(_ => save(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    /// <summary>A save asked for by the window hasn't ended yet.</summary>
    internal bool HasSavesUnderWay { get { lock (_queueGate) return !_queued.IsCompleted; } }

    /// <summary>Completes once every save asked for so far has ended, however
    /// it ended. Quitting waits for it.</summary>
    internal Task WhenSaved()
    {
        lock (_queueGate)
            return _queued.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    // There are no supported out-of-transaction mutations of Current. Save
    // therefore refreshes and persists the latest disk state, never a stale
    // instance snapshot. Writers must express changes through Update.
    public void Save()
    {
        MutateAndSave(_ => { });
        RaiseChanged();
    }

    public void UpdateQuiet(Action<AppConfig> mutate) => MutateAndSave(mutate);

    /// <summary>Commits an editor draft while retaining operation results which
    /// may have changed since the dialog opened, including scheduled-process writes.
    /// Erase/reset commands update those results explicitly before calling here.</summary>
    public void SaveBackupEdit(Backup draft) => Update(BackupEdit(draft));

    /// <summary><see cref="SaveBackupEdit"/> for the window's thread (<see cref="UpdateAsync"/>).</summary>
    public Task SaveBackupEditAsync(Backup draft) => UpdateAsync(BackupEdit(draft));

    private static Action<AppConfig> BackupEdit(Backup draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        // Copied now: the window may change the draft while it is saved.
        var edited = JsonSerializer.Deserialize<Backup>(JsonSerializer.Serialize(draft, Json), Json)!;
        return config =>
        {
            var index = config.Backups.FindIndex(b => b.Id == edited.Id);
            if (index < 0) { config.Backups.Add(edited); return; }
            var latest = config.Backups[index];
            PreserveBackupOutcomes(edited, latest);
            config.Backups[index] = edited;
        };
    }

    /// <summary>Apply an administrator-approved service configuration while
    /// retaining newer operation results in the service's private state. This
    /// is internal: a desktop request cannot supply configuration bytes.</summary>
    internal void ApplyServiceApproval(AppConfig approved)
    {
        var next = JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(approved, Json), Json)!;
        Update(current =>
        {
            foreach (var backup in next.Backups)
            {
                var previous = current.Backups.SingleOrDefault(b => b.Id == backup.Id);
                if (previous is not null) PreserveBackupOutcomes(backup, previous);
            }
            current.SchemaVersion = next.SchemaVersion;
            current.Backups = next.Backups;
            current.BackupsInSavedOrder = next.BackupsInSavedOrder;
            current.Destinations = next.Destinations;
            current.Preferences = next.Preferences;
            current.Monitoring = next.Monitoring;
            current.Notifications = next.Notifications;
            current.Mail = next.Mail;
            current.Restore = next.Restore;
            current.Logging = next.Logging;
            current.Limits = next.Limits;
            current.RcloneOAuthApps = next.RcloneOAuthApps;
        });
    }

    private static void PreserveBackupOutcomes(Backup edited, Backup latest)
    {
            edited.CreatedUtc = latest.CreatedUtc;
            if (!string.IsNullOrEmpty(latest.SnapshotIdSeed)) edited.SnapshotIdSeed = latest.SnapshotIdSeed;
            edited.LastRunStartUtc = latest.LastRunStartUtc;
            edited.LastRunEndUtc = latest.LastRunEndUtc;
            edited.LastRunStatus = latest.LastRunStatus;
            edited.LastRunSummary = latest.LastRunSummary;
            edited.LastSuccessUtc = latest.LastSuccessUtc;
            edited.LastNotificationFiredUtc = latest.LastNotificationFiredUtc;
            edited.LastNotifiedStatus = latest.LastNotifiedStatus;
            edited.LastVerifyUtc = latest.LastVerifyUtc;
            edited.LastVerifyPass = latest.LastVerifyPass;
            edited.LastVerifySummary = latest.LastVerifySummary;
            edited.LastVerifyWasSample = latest.LastVerifyWasSample;
            var comparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var sources = new HashSet<string>(edited.SourcePaths, comparison);
            edited.SourceLastSizeBytes = new Dictionary<string, long>(comparison);
            foreach (var pair in latest.SourceLastSizeBytes)
                if (sources.Contains(pair.Key)) edited.SourceLastSizeBytes[pair.Key] = pair.Value;
            // A new manual grace reset survives editing. A completed successful
            // run supersedes older resets; another newer manual reset also wins.
            if (latest.SkipNotificationGraceResetUtc is { } reset &&
                (edited.SkipNotificationGraceResetUtc is null || reset > edited.SkipNotificationGraceResetUtc))
                edited.SkipNotificationGraceResetUtc = reset;
            if (edited.SkipNotificationGraceResetUtc <= latest.LastSuccessUtc)
                edited.SkipNotificationGraceResetUtc = null;
    }

    private void MutateAndSave(Action<AppConfig> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        // False while the change itself is made: a fault of ours, not the file's.
        var saving = true;
        try
        {
            lock (_writeGate)
            {
                lock (_gate)
                    if (!_loaded)
                        throw new InvalidOperationException("Settings have not been loaded successfully. Reload them before saving changes.");
                using var transaction = StateFileLock.Acquire(_path);
                // Refresh INSIDE the inter-process transaction. A scheduled run
                // may have persisted status while the GUI held an older snapshot.
                // A read failure must propagate; falling back would lose its edits.
                var latest = FileAccessRetry.Get(ReadCurrentFile, _path);
                MigrateLegacyNotificationModel(latest);
                saving = false;
                mutate(latest);
                saving = true;
                // Written outside _gate: a held file is waited out while readers
                // keep the settings as last saved; they see the change once saved.
                var hash = WriteFile(latest);
                lock (_gate)
                {
                    _current = latest;
                    _lastKnownFileHash = hash;
                }
            }
        }
        catch (Exception ex) when (saving && ex is not OperationCanceledException) { ex.Data[NotSavedMark] = true; throw; }
    }

    private const string NotSavedMark = "Backspace.SettingsNotSaved";

    /// <summary>The error is that a change of the settings couldn't be saved
    /// (a full disk, settings from a newer version). It keeps its own type.</summary>
    internal static bool IsNotSaved(Exception? error) => error is not null
        && (error.Data.Contains(NotSavedMark) || IsNotSaved((error as AggregateException)?.InnerException));

    /// <summary>Settings read from a settings copy kept with the backups (U355).</summary>
    internal static AppConfig ParseRecovered(string json)
    {
        // A copy saved by another version is read like the settings (U378 audit):
        // refused if this version can't use it, brought up to date if older.
        var config = SettingsMigrations.Read(json, Json).Config;
        MigrateLegacyNotificationModel(config);
        return config;
    }

    /// <summary>Replaces every setting with those brought back from a settings
    /// copy (U355). The settings they replace are kept beside them as
    /// <c>config.json</c> + <paramref name="keptSuffix"/>.</summary>
    internal void ReplaceWithRecovered(AppConfig recovered, string keptSuffix)
    {
        lock (_writeGate)
        {
            using (StateFileLock.Acquire(_path))
            {
                if (File.Exists(_path)) FileAccessRetry.Run(() => File.Copy(_path, _path + keptSuffix, overwrite: false), _path);
                var hash = WriteFile(recovered);
                lock (_gate)
                {
                    _current = recovered;
                    _loaded = true;
                    _lastKnownFileHash = hash;
                }
            }
        }
        RaiseChanged();
    }

    private AppConfig ReadCurrentFile()
    {
        string text;
        using (var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(stream))
            text = reader.ReadToEnd();
        // Saved meanwhile by a version this one can't follow (U378): refuse the
        // change (RefusedException) rather than write the settings back in an
        // older format. An older one saved meanwhile is copied first.
        var (config, format) = SettingsMigrations.Read(RunStateFile.Merge(text, RunStateFile.Read(_path), out _), Json);
        if (format < SettingsMigrations.Current) SettingsMigrations.KeepCopy(_path, format);
        return config;
    }

    /// <summary>
    /// Fires <see cref="Changed"/> outside the gate (subscribers might
    /// call back into <see cref="Update"/>; firing inside the lock would
    /// nest reentrantly — currently safe with `lock` semantics, but
    /// fragile). Catches subscriber exceptions individually so one
    /// throwing handler doesn't starve the rest.
    /// </summary>
    private void RaiseChanged()
    {
        var handler = Changed;
        if (handler is null) return;
        foreach (var d in handler.GetInvocationList())
        {
            try { ((EventHandler)d).Invoke(this, EventArgs.Empty); }
            catch (Exception ex) { _log.Warning(ex, "Config.Changed subscriber threw"); }
        }
    }

    private void Save_NoLock() => _lastKnownFileHash = WriteFile(_current, _loaded);

    /// <summary>Writes <paramref name="config"/> to the settings file
    /// (atomic replace, keeping a .bak) and returns the hash of what was written.</summary>
    private byte[] WriteFile(AppConfig config, bool loaded = true)
    {
        config.SchemaVersion = SettingsMigrations.Current;
        // Refuse to write while the on-disk config is still unread (a
        // transient IOException or permission issue during Load left
        // _loaded=false; _current is the field-initialised empty
        // default). Persisting that empty default would silently
        // discard the user's actual config the moment any Update
        // triggers — exactly the regression the audit flagged.
        if (!loaded)
        {
            _log.Warning("Save refused — initial Load has not completed; existing settings were left untouched");
            throw new InvalidOperationException("Settings have not been loaded successfully.");
        }
        AppPaths.EnsureAll();
        // The runs' results go beside the settings (U424), first: settings
        // saved without them and runs not yet saved would read as never run.
        var root = JsonSerializer.SerializeToNode(config, Json)!.AsObject();
        var runState = RunStateFile.Split(root).ToJsonString(Json);
        RunStateFile.Write(_path, runState);
        var text = root.ToJsonString(Json);
        // Unchanged settings are not written again: Dropbox and the settings
        // copy kept with the backups see a change only when a setting changed.
        var written = Encoding.UTF8.GetBytes(text);
        try
        {
            if (File.Exists(_path) && FileAccessRetry.Get(() => File.ReadAllBytes(_path), _path).AsSpan().SequenceEqual(written))
                return RunStateFile.Hash(written, runState);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
        var tmp = _path + $".{Guid.NewGuid():N}.tmp";
        var replacing = false;
        try
        {
            // Pre-clear any stale .tmp left over from a prior crashed
            // save — File.WriteAllText overwrites fine, but AV scanners
            // sometimes hold a transient handle on a freshly-created
            // .tmp that makes the subsequent File.Replace fail with
            // sharing violation. Best-effort delete here narrows that
            // window.
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }

            using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(written);
                output.Flush(flushToDisk: true);
            }
            // A security scanner or sync client can briefly hold either
            // filename during an atomic replace. Retry only Windows errors
            // whose documented outcome leaves both filenames intact. Keep
            // the bounded backoff aligned with other durable-file writers;
            // the maximum wait is 1.55 seconds, and persistent locks still
            // surface as a save failure instead of risking a partial write.
            // U135 (4 November 2026): no limit any more. With the portable
            // folder in Dropbox, a lock can outlast any short wait; the save
            // waits until the file is free (a notice after a few seconds).
            replacing = true;
            FileAccessRetry.Run(() =>
            {
                if (File.Exists(_path))
                    File.Replace(tmp, _path, destinationBackupFileName: _path + ".bak");
                else
                    File.Move(tmp, _path);
            }, _path);
            _log.Debug("Saved config: {BackupCount} backup(s), {DestCount} destination(s)",
                config.Backups.Count, config.Destinations.Count);
            return RunStateFile.Hash(written, runState);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Failed to save config to {Path}", _path);
            // An uncertain Windows replacement may already have renamed the
            // original. Preserve both the pending settings and the .bak.
            // A copy that never got as far as the replacement is only
            // clutter beside the settings: remove it.
            if (!replacing) { try { File.Delete(tmp); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { } }
            throw;
        }
    }
}
