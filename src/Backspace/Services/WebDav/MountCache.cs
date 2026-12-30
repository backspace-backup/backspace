using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Backspace.Services.WebDav;

/// <summary>
/// The copies of the files programs open in one mounted backup, below this
/// computer's engine folder. They are no longer encrypted, so they go when the
/// mount does (U438): before, every file ever opened in a mounted backup
/// stayed there for good. A Backspace that ends without unmounting leaves them
/// to the next one's start. A check's temporary cache is kept the same way (U463).
/// </summary>
internal sealed class MountCache : IDisposable
{
    /// <summary>Held open while the mount lasts: a folder whose file can be
    /// taken belongs to no mount any more.</summary>
    internal const string LockName = "in-use";

    private readonly FileStream _inUse;
    internal string Folder { get; }

    private MountCache(string folder, FileStream inUse) { Folder = folder; _inUse = inUse; }

    internal static MountCache Open(string? root = null)
    {
        var folder = Path.Combine(root ?? EngineWorkPaths.MountCacheDir, Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return new MountCache(folder, new FileStream(Path.Combine(folder, LockName), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None));
    }

    /// <summary>Called once the mount has ended. What a program still has open
    /// is deleted when it lets go, within half a minute, or else at the next start.</summary>
    public void Dispose()
    {
        _inUse.Dispose();
        if (Delete(Folder)) return;
        _ = Task.Run(async () =>
        {
            for (var i = 0; i < 30 && !Delete(Folder); i++) await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        });
    }

    /// <summary>At start: the copies of mounts that ended with their Backspace,
    /// and those earlier versions kept.</summary>
    internal static void RemoveLeftovers(string? root = null)
    {
        root ??= EngineWorkPaths.MountCacheDir;
        if (!Directory.Exists(root)) return;
        var removed = 0;
        foreach (var folder in Directory.EnumerateDirectories(root).ToList())
        {
            var inUse = Path.Combine(folder, LockName);
            try
            {
                if (File.Exists(inUse)) using (new FileStream(inUse, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                // Another Backspace may be making it: its file comes right after.
                else if (Guid.TryParseExact(Path.GetFileName(folder), "N", out _)
                         && DateTime.UtcNow - Directory.GetCreationTimeUtc(folder) < TimeSpan.FromMinutes(1)) continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            if (Delete(folder)) removed++;
        }
        if (removed > 0) AppLogger.For<MountCache>().Information("Removed {Count} folders in {Folder} whose mount or check ended with its Backspace", removed, root);
    }

    /// <summary>Directory.Delete removes a link itself, never what it leads to.</summary>
    private static bool Delete(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) OwnFolder.Delete(folder, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return !Directory.Exists(folder); }
    }
}
