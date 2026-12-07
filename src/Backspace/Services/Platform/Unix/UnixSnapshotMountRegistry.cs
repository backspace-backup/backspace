using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services.WebDav;
using Serilog;

namespace Backspace.Services.Platform.Unix;

/// <summary>
/// Opening a backup as a drive on macOS and Linux (U333; owner, 7 December
/// 2026: "Address ALL the gaps"). The same tree Windows shows through WinFsp
/// (<see cref="BackupMountTreeProvider"/>: one folder per source, one per
/// chosen revision, read before the folder appears) is served by
/// <see cref="LoopbackWebDavServer"/> and mounted read-only by the system:
/// <list type="bullet">
/// <item>macOS: its own WebDAV client (<c>mount_webdav</c>); nothing to
/// install. The volume shows in Finder's sidebar.</item>
/// <item>Linux: the bundled rclone mounts it through FUSE (the fuse3 package,
/// installed on most desktops). When it isn't, Backspace installs it with the
/// system's package manager after asking, as Windows installs WinFsp (U333;
/// owner: "Backspace should take care of everything like on Windows"); the
/// system asks for the password.</item>
/// </list>
/// The folder is in this account's Backspace folder (mounts/&lt;backup&gt;)
/// and opens in the file manager. Quit unmounts it, as on Windows.
/// </summary>
public sealed class UnixSnapshotMountRegistry : ISnapshotMountRegistry
{
    private static ILogger _log => AppLogger.For<UnixSnapshotMountRegistry>();

    private sealed class Mounted(string folder, LoopbackWebDavServer server, BackupMountTreeProvider provider, IDisposable readers, Process? rclone, string description) : IAsyncDisposable
    {
        public string Folder { get; } = folder;
        public string Description { get; } = description;
        public async ValueTask DisposeAsync()
        {
            try { Unmount(Folder); }
            catch (Exception ex) { _log.Warning(ex, "Unmounting {Folder} failed", Folder); }
            if (rclone is not null)
            {
                try { if (!rclone.WaitForExit(5000)) rclone.Kill(); } catch (InvalidOperationException) { }
                rclone.Dispose();
            }
            await server.DisposeAsync().ConfigureAwait(false);
            provider.Dispose();
            readers.Dispose();
            try { Directory.Delete(Folder); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private readonly ConcurrentDictionary<string, Mounted> _byBackupId = new();
    private readonly ConcurrentDictionary<string, string> _progress = new();
    private readonly ConcurrentDictionary<string, int> _percent = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _cancelGate = new();
    private CancellationTokenSource _pendingCancellation = new();
    private int _pendingCount;

    public event Action<string>? Changed;
    public bool HasPendingOperations => Volatile.Read(ref _pendingCount) != 0;
    public bool HasMounts => !_byBackupId.IsEmpty;

    /// <summary>Opens the file manager at the mount, or not (tests).</summary>
    public bool OpenFileManager { get; set; } = true;

    /// <summary>Asks before installing FUSE, as Windows asks before WinFsp.</summary>
    public Func<Task<bool>>? RequestInstallConsent { get; set; }

    /// <summary>Test-only: runs the install instead of the password prompt.</summary>
    internal static Func<string, Task>? InstallOverride;

    /// <summary>The root step that installs FUSE with this distribution's
    /// package manager; null when there is none Backspace knows.</summary>
    internal static string? FuseInstallScript()
    {
        if (!OperatingSystem.IsLinux()) return null;
        if (UnixSounds.OnPath("apt-get"))
            return "export DEBIAN_FRONTEND=noninteractive; apt-get install -y fuse3 || { apt-get update && apt-get install -y fuse3; }";
        if (UnixSounds.OnPath("dnf")) return "dnf install -y fuse3";
        if (UnixSounds.OnPath("zypper")) return "zypper --non-interactive install fuse3";
        if (UnixSounds.OnPath("pacman")) return "pacman -S --noconfirm --needed fuse3";
        if (UnixSounds.OnPath("apk")) return "apk add fuse3";
        return null;
    }

    /// <summary>Installs FUSE after asking; null once it can mount, else why not.</summary>
    internal async Task<string?> InstallFuseAsync(string backupId, CancellationToken ct)
    {
        if (FuseInstallScript() is not { } script) return Missing();
        Report(backupId, "Installing FUSE");
        if (RequestInstallConsent is { } prompt)
        {
            bool ok;
            try { ok = await prompt().WaitAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.Warning(ex, "The FUSE install question failed; treated as Not now"); ok = false; }
            if (!ok) return "Opening a backup as a folder needs FUSE. Click Mount again whenever you're ready and accept the install.";
        }
        try
        {
            if (InstallOverride is { } install) await install(script).ConfigureAwait(false);
            else await UnixBackgroundService.RunElevatedAsync(script, mac: false).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return "FUSE wasn't installed: the password prompt was cancelled. Click Mount again to try again."; }
        catch (IOException ex) { return "FUSE couldn't be installed: " + ex.Message; }
        _log.Information("FUSE installed on the first Mount");
        return Missing();
    }

    /// <summary>Where mounts go; tests point it elsewhere.</summary>
    internal static string MountsRoot = Path.Combine(LocalFilesRemoval.LocalFolder, "mounts");

    public void CancelPending()
    {
        CancellationTokenSource prior;
        lock (_cancelGate) { prior = _pendingCancellation; _pendingCancellation = new(); }
        prior.Cancel();
        prior.Dispose();
    }

    public string? GetMountedDrive(string backupId) =>
        _byBackupId.TryGetValue(backupId, out var m) && IsMountPoint(m.Folder) ? m.Folder : null;
    public string? GetMountProgress(string backupId) => _progress.TryGetValue(backupId, out var t) ? t : null;
    public int? GetMountPercent(string backupId) => _percent.TryGetValue(backupId, out var p) ? p : null;
    public string? GetMountedDescription(string backupId) =>
        GetMountedDrive(backupId) is not null && _byBackupId.TryGetValue(backupId, out var m) ? m.Description : null;

    public void OpenInExplorer(string backupId)
    {
        if (GetMountedDrive(backupId) is { } folder) OpenFolder(folder);
    }

    public async Task UnmountAsync(string backupId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { if (_byBackupId.TryRemove(backupId, out var m)) await m.DisposeAsync().ConfigureAwait(false); }
        finally { _gate.Release(); Changed?.Invoke(backupId); }
    }

    public Task<MountResult> MountForAsync(Backup backup, CancellationToken ct = default) => MountAsync(backup, null, ct);
    public Task<MountResult> MountForAsync(Backup backup, MountSelection selection, CancellationToken ct = default) => MountAsync(backup, selection, ct);

    private async Task<MountResult> MountAsync(Backup backup, MountSelection? selection, CancellationToken ct)
    {
        if (backup is null) return MountResult.Failed("No backup selected.");
        CancellationTokenSource pending;
        lock (_cancelGate) pending = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token, _pendingCancellation.Token);
        using var linked = pending;
        Interlocked.Increment(ref _pendingCount);
        Report(backup.Id, "Starting");
        try
        {
            await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
            try { return await MountCoreAsync(backup, selection, linked.Token).ConfigureAwait(false); }
            finally { _gate.Release(); }
        }
        finally
        {
            Interlocked.Decrement(ref _pendingCount);
            _progress.TryRemove(backup.Id, out _);
            _percent.TryRemove(backup.Id, out _);
            Changed?.Invoke(backup.Id);
        }
    }

    private void Report(string backupId, string text, int? percent = null)
    {
        if (percent is { } p) _percent[backupId] = p; else _percent.TryRemove(backupId, out _);
        _progress[backupId] = text;
        Changed?.Invoke(backupId);
    }

    /// <summary>Why this computer can't mount, or null when it can.</summary>
    internal static string? Missing()
    {
        if (OperatingSystem.IsMacOS())
            return File.Exists("/sbin/mount_webdav") ? null : "macOS's WebDAV client (/sbin/mount_webdav) is missing on this Mac.";
        if (OperatingSystem.IsLinux())
            return UnixSounds.OnPath("fusermount3") || UnixSounds.OnPath("fusermount") ? null
                : "Opening a backup as a folder needs FUSE (the fuse3 package), and Backspace doesn't know this system's package manager. Install fuse3, then click Mount again.";
        return "Not available on this system.";
    }

    private async Task<MountResult> MountCoreAsync(Backup backup, MountSelection? selection, CancellationToken ct)
    {
        if (_byBackupId.TryGetValue(backup.Id, out var existing))
        {
            if (IsMountPoint(existing.Folder))
            {
                if (OpenFileManager) OpenFolder(existing.Folder);
                return MountResult.Ok(existing.Folder);
            }
            if (_byBackupId.TryRemove(backup.Id, out var stale)) await stale.DisposeAsync().ConfigureAwait(false);
        }
        if (Missing() is not null && await InstallFuseAsync(backup.Id, ct).ConfigureAwait(false) is { } missing) return MountResult.Failed(missing);
        if (backup.SourcePaths.Count == 0 || backup.Targets.Count == 0)
            return MountResult.Failed("Add a source folder and destination before mounting.");
        var target = backup.Targets[0];
        var destination = ServiceLocator.Config.Current.Destinations.FirstOrDefault(d => d.Id == target.DestinationId);
        if (destination is null) return MountResult.Failed("This backup's first destination is missing from config.");

        var readers = await SnapshotReaders.HoldAsync(destination, target.StorageName, SnapshotReaders.Kind.Mount,
            waiting => { if (waiting.Length > 0) Report(backup.Id, waiting); }, ct).ConfigureAwait(false);
        BackupMountTreeProvider? provider = null;
        LoopbackWebDavServer? server = null;
        try
        {
            if (selection is null)
            {
                Report(backup.Id, "Reading the backup's revisions");
                selection = await MountSelection.LatestAsync(backup, ct).ConfigureAwait(false);
            }
            selection = new MountSelection(selection.Sources
                .Where(s => backup.SourcePaths.Contains(s.Path, StringComparer.Ordinal) && s.Revisions.Count > 0).ToList());
            var cacheDir = Path.Combine(EngineWorkPaths.MountCacheDir, backup.Id);
            provider = new BackupMountTreeProvider(ServiceLocator.Engine, backup, destination, target.StorageName, cacheDir, selection);
            var reading = new Progress(r => Report(backup.Id, ReadingText(r), r.Percent));
            if (await provider.PrepareAsync(reading, ct).ConfigureAwait(false) == 0)
            {
                Cleanup();
                return MountResult.Failed("No snapshots yet. Run a backup first, then come back to mount it.");
            }
            server = new LoopbackWebDavServer(provider);
            server.Start();
            var folder = Path.Combine(MountsRoot, FolderName(backup.Name));
            if (IsMountPoint(folder)) Unmount(folder); // Left by a Backspace that didn't quit cleanly.
            Directory.CreateDirectory(folder);
            Report(backup.Id, "Opening the folder");
            var rclone = await MountAsync(server.Url, folder, backup.Name, ct).ConfigureAwait(false);
            var mount = new Mounted(folder, server, provider, readers, rclone, selection.Describe());
            _byBackupId[backup.Id] = mount;
            _log.Information("Mounted {Backup} at {Folder}", backup.Name, folder);
            if (OpenFileManager) OpenFolder(folder);
            return MountResult.Ok(folder);
        }
        catch (OperationCanceledException) { Cleanup(); throw; }
        catch (Exception ex)
        {
            Cleanup();
            _log.Error(ex, "Mounting {Backup} failed", backup.Name);
            return MountResult.Failed("Couldn't open the backup as a folder: " + ex.Message);
        }

        void Cleanup()
        {
            if (server is not null) server.DisposeAsync().AsTask().GetAwaiter().GetResult();
            provider?.Dispose();
            readers.Dispose();
        }
    }

    private sealed class Progress(Action<MountReading> report) : IProgress<MountReading>
    {
        public void Report(MountReading value) => report(value);
    }

    internal static string ReadingText(MountReading reading)
    {
        var which = reading.Count > 1 ? $", revision {reading.Index} of {reading.Count}" + (reading.Revision is { } r ? $" ({r})" : "") : "";
        return "Reading the backup's folders" + which + (reading.Files > 0 ? $": {reading.Files:N0} files so far" : "");
    }

    /// <summary>The backup's name as a folder name.</summary>
    internal static string FolderName(string name)
    {
        var clean = new string(name.Select(c => c is '/' or '\0' or ':' ? '-' : c).ToArray()).Trim().TrimStart('.');
        return clean.Length == 0 ? "Backup" : clean;
    }

    /// <summary>Mounts <paramref name="url"/> at <paramref name="folder"/> and
    /// waits until the system shows it there. Linux returns the rclone
    /// process serving the mount.</summary>
    internal static async Task<Process?> MountAsync(string url, string folder, string volumeName, CancellationToken ct)
    {
        Process? rclone = null;
        if (OperatingSystem.IsMacOS())
        {
            var (code, output) = await RunAsync("/sbin/mount_webdav", ct, "-o", "rdonly", "-v", volumeName, url, folder).ConfigureAwait(false);
            if (code != 0) throw new IOException($"macOS could not mount it (mount_webdav {code}): {output.Trim()}");
        }
        else
        {
            var start = new ProcessStartInfo(AppPaths.RcloneBinary) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var a in new[] { "mount", ":webdav:", folder, "--webdav-url", url, "--read-only", "--dir-cache-time", "1000h",
                         // A revision never changes: its whole folder list is read
                         // in the background as it mounts, and the kernel keeps
                         // what it learned (first walk of 6,000 files took 3.3 s
                         // folder by folder on GitHub's Linux machine).
                         "--vfs-refresh", "--attr-timeout", "1h",
                         "--volname", volumeName, "--config", "" })
                start.ArgumentList.Add(a);
            if (RcloneLogFile is { } log) { start.ArgumentList.Add("--log-level"); start.ArgumentList.Add("DEBUG"); start.ArgumentList.Add("--log-file"); start.ArgumentList.Add(log); }
            else { start.ArgumentList.Add("--log-level"); start.ArgumentList.Add("ERROR"); }
            rclone = Process.Start(start) ?? throw new IOException("rclone did not start.");
            // Read for as long as rclone runs, not just while mounting: a pipe
            // left full would stall it.
            var errors = rclone.StandardError.ReadToEndAsync(CancellationToken.None);
            _ = rclone.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var mountedAt = DateTime.UtcNow;
            while (!IsMountPoint(folder))
            {
                if (rclone.HasExited) throw new IOException("rclone could not mount it: " + (await errors.ConfigureAwait(false)).Trim());
                if (DateTime.UtcNow - mountedAt > TimeSpan.FromSeconds(30)) { rclone.Kill(); throw new IOException("The folder didn't appear within 30 seconds."); }
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
        }
        if (!IsMountPoint(folder)) throw new IOException("The system reported the mount, but the folder doesn't show it.");
        return rclone;
    }

    /// <summary>Tests: rclone's full log goes to this file.</summary>
    internal static string? RcloneLogFile;

    internal static void Unmount(string folder)
    {
        if (!IsMountPoint(folder)) return;
        if (OperatingSystem.IsMacOS()) Run("/sbin/umount", folder);
        else if (UnixSounds.OnPath("fusermount3")) Run("fusermount3", "-u", folder);
        else Run("fusermount", "-u", folder);
    }

    /// <summary>A folder with something else mounted on it: its device
    /// differs from its parent's (Linux: listed in /proc/self/mounts).</summary>
    internal static bool IsMountPoint(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return false;
            var full = Path.GetFullPath(folder).TrimEnd('/');
            if (OperatingSystem.IsLinux() && File.Exists("/proc/self/mounts"))
                return File.ReadLines("/proc/self/mounts").Select(l => l.Split(' ')).Any(p => p.Length > 1 && Unescape(p[1]) == full);
            if (OperatingSystem.IsMacOS())
            {
                var (code, output) = RunAsync("/sbin/mount", CancellationToken.None).GetAwaiter().GetResult();
                // /var and /tmp are links to /private/...: mount lists the real path.
                return code == 0 && output.Split('\n').Any(l => l.Contains(" on " + full + " (", StringComparison.Ordinal)
                    || l.Contains(" on /private" + full + " (", StringComparison.Ordinal));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return false;
    }

    /// <summary>/proc/mounts writes a space as \040.</summary>
    private static string Unescape(string field) => System.Text.RegularExpressions.Regex.Replace(field, @"\\([0-7]{3})",
        m => ((char)Convert.ToInt32(m.Groups[1].Value, 8)).ToString());

    internal static void OpenFolder(string folder)
    {
        try
        {
            var start = new ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open") { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add(folder);
            using var _ = Process.Start(start);
        }
        catch (Exception ex) { _log.Warning(ex, "Could not open {Folder} in the file manager", folder); }
    }

    private static void Run(string program, params string[] args) => RunAsync(program, CancellationToken.None, args).GetAwaiter().GetResult();

    private static async Task<(int Code, string Output)> RunAsync(string program, CancellationToken ct, params string[] args)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var p = Process.Start(start) ?? throw new IOException(program + " did not start.");
        var output = p.StandardOutput.ReadToEndAsync(ct);
        var error = p.StandardError.ReadToEndAsync(ct);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        try { await p.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { try { p.Kill(); } catch (InvalidOperationException) { } throw; }
        return (p.ExitCode, await output.ConfigureAwait(false) + await error.ConfigureAwait(false));
    }

    public async Task DisposeAllAsync()
    {
        _shutdown.Cancel();
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var kv in _byBackupId.ToArray())
            {
                _byBackupId.TryRemove(kv.Key, out _);
                try { await kv.Value.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { _log.Warning(ex, "Unmounting {Backup} on quit failed", kv.Key); }
                Changed?.Invoke(kv.Key);
            }
        }
        finally { _gate.Release(); }
    }
}
