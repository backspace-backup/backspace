using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Backspace.Services.WebDav;

namespace Backspace.Services;

/// <summary>What a Backspace that was ended by force (a crash, a power loss,
/// a restart of the computer) had no time to remove, and nothing else would
/// ever remove: looked for each time one starts, the window's and the
/// background service's (U463, 30 December 2026). In a backup's storage, see
/// <see cref="HalfWrittenFiles"/>.</summary>
internal static partial class LeftBehind
{
    /// <summary>restic's names for its temporary files have a random number.</summary>
    [GeneratedRegex(@"^tmp-[0-9]+\z")]
    private static partial Regex CacheFile();

    /// <summary>Files restic could still be writing are left alone: nothing
    /// says whose they are, and its caches may be another program's too.</summary>
    private static readonly TimeSpan Old = TimeSpan.FromDays(1);

    internal static void Remove()
    {
        foreach (var (what, remove) in new (string, Action)[]
        {
            ("restore checks", BackupVerifier.SweepStaleScratchDirs),
            ("restores", () => RestoreStaging.RemoveLeftovers()),
            ("checks", () => MountCache.RemoveLeftovers(EngineWorkPaths.CheckCacheDir)),
            ("checks of earlier versions", () => RemoveCheckCaches(Path.GetTempPath())),
            ("the service's checks of earlier versions", () => RemoveCheckCaches(EngineWorkPaths.ScratchDir)),
            ("cancelled listings", () => RemoveHalfRead(ResticCache)),
        })
            try { remove(); }
            catch (Exception ex) { AppLogger.For(nameof(LeftBehind)).Debug(ex, "Could not remove what {What} left behind", what); }
    }

    /// <summary>Where restic keeps its cache for this account (its own rule).</summary>
    internal static string ResticCache => Environment.GetEnvironmentVariable("RESTIC_CACHE_DIR") is { Length: > 0 } chosen ? chosen
        : OperatingSystem.IsMacOS() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches", "restic")
        : OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "restic")
        : Path.Combine(Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { Length: > 0 } cache ? cache
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache"), "restic");

    /// <summary>The temporary caches checks made in the temporary folder until
    /// 1.28.6: as large as the repository's index and folder lists. restic
    /// goes on without one, should a check of another program still run.</summary>
    internal static void RemoveCheckCaches(string folder)
    {
        if (!Directory.Exists(folder)) return;
        foreach (var cache in Directory.EnumerateDirectories(folder, "restic-check-cache-*").ToList())
            try { if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(cache) > Old) OwnFolder.Delete(cache, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLogger.For(nameof(LeftBehind)).Debug(ex, "Could not remove {Folder}", cache); }
    }

    /// <summary>Parts of a listing restic was reading into its cache when it
    /// was stopped: its own cleanup removes whole caches only.</summary>
    internal static void RemoveHalfRead(string cache)
    {
        if (!Directory.Exists(cache)) return;
        foreach (var kind in Directory.EnumerateDirectories(cache)
            .SelectMany(repository => new[] { "data", "index", "snapshots" }.Select(kind => Path.Combine(repository, kind))).Where(Directory.Exists))
            foreach (var folder in Directory.EnumerateDirectories(kind))
                foreach (var file in Directory.EnumerateFiles(folder, "tmp-*").Where(f => CacheFile().IsMatch(Path.GetFileName(f))).ToList())
                    try { if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > Old) File.Delete(file); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLogger.For(nameof(LeftBehind)).Debug(ex, "Could not remove {File}", file); }
    }
}

/// <summary>The folder a restore's files first arrive in, noted while the
/// restore runs: it is in the person's own folder, where nobody would look for
/// it after a crash, and as large as the restore (U463). The note is held open
/// as long, so one that can be opened belongs to no restore any more.</summary>
internal sealed partial class RestoreStaging : IDisposable
{
    internal const string Prefix = ".backspace-restore-";

    [GeneratedRegex(@"^\.backspace-restore-[0-9a-f]{32}\z")]
    private static partial Regex Name();

    private readonly string _staging;
    private readonly string? _note;
    private readonly FileStream? _held;

    /// <summary>Called before the folder is made. A note that can't be written
    /// never stops a restore.</summary>
    internal RestoreStaging(string staging, string? notes = null)
    {
        _staging = staging;
        // A restore check's whole folder goes by itself.
        if (PickerExclusions.IsStrictlyUnder(staging, BackupVerifier.VerifyRoot)) return;
        try
        {
            notes ??= EngineWorkPaths.RestoreStagingDir;
            Directory.CreateDirectory(notes);
            _note = Path.Combine(notes, Guid.NewGuid().ToString("N") + ".txt");
            _held = new FileStream(_note, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            _held.Write(Encoding.UTF8.GetBytes(Path.GetFullPath(staging)));
            _held.Flush(flushToDisk: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLogger.For<RestoreStaging>().Debug(ex, "Could not note where a restore's files arrive"); }
    }

    /// <summary>The note stays when the folder does: the next start tries again.</summary>
    public void Dispose()
    {
        _held?.Dispose();
        try { if (_note is not null && !Directory.Exists(_staging)) File.Delete(_note); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLogger.For<RestoreStaging>().Debug(ex, "Could not remove a restore's note"); }
    }

    internal static void RemoveLeftovers(string? notes = null)
    {
        notes ??= EngineWorkPaths.RestoreStagingDir;
        if (!Directory.Exists(notes)) return;
        foreach (var note in Directory.EnumerateFiles(notes, "*.txt").ToList())
            try
            {
                string staging;
                using (var held = new FileStream(note, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                using (var text = new StreamReader(held, Encoding.UTF8)) staging = text.ReadToEnd();
                // Only what a restore makes, whatever the note says. One cut
                // short by the power loss itself names nothing.
                if (Path.IsPathFullyQualified(staging) && Name().IsMatch(Path.GetFileName(staging)))
                {
                    // Its drive or network folder is away: at another start.
                    if (!Directory.Exists(Path.GetPathRoot(staging)) || !Directory.Exists(staging) && !Directory.Exists(Path.GetDirectoryName(staging))) continue;
                    if (Directory.Exists(staging))
                    {
                        ResticEngine.DeleteStagingTree(staging);
                        if (Directory.Exists(staging)) continue;
                        AppLogger.For<RestoreStaging>().Information("Removed the temporary folder of a restore that was cut short: {Folder}", staging);
                    }
                }
                File.Delete(note);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { AppLogger.For<RestoreStaging>().Debug(ex, "A restore's temporary folder stays for now ({Note})", note); }
    }
}
