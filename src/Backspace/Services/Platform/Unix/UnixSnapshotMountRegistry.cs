using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services.Fuse;
using Backspace.Services.WebDav;
using Serilog;

namespace Backspace.Services.Platform.Unix;

/// <summary>
/// Opening a backup as a drive on macOS and Linux (U333; owner, 7 December
/// 2026: "Address ALL the gaps"; 9 December: "failure is not an option"). The
/// same tree Windows shows through WinFsp (<see cref="BackupMountTreeProvider"/>:
/// one folder per source, one per chosen revision, read before the folder
/// appears) is served by Backspace itself through FUSE, as WinFsp does on
/// Windows (<see cref="FuseMount"/>):
/// <list type="bullet">
/// <item>Linux: libfuse 3 (the fuse3 package, installed on most desktops).
/// When it isn't there, Backspace installs it with the system's package
/// manager after asking, as Windows installs WinFsp (owner: "Backspace should
/// take care of everything like on Windows"); the system asks for the
/// password.</item>
/// <item>macOS: FUSE-T (no kernel extension), offered on the first Mount and
/// installed after the password.</item>
/// </list>
/// When FUSE can't be used (FUSE-T declined, or a library that won't mount),
/// the tree is served by <see cref="LoopbackWebDavServer"/> instead and mounted
/// by macOS's WebDAV client or, on Linux, the bundled rclone, as before.
/// The folder is in this account's Backspace folder (mounts/&lt;backup&gt;)
/// and opens in the file manager. Quit unmounts it, as on Windows.
/// </summary>
public sealed class UnixSnapshotMountRegistry : ISnapshotMountRegistry
{
    private static ILogger _log => AppLogger.For<UnixSnapshotMountRegistry>();

    private sealed class Mounted(string folder, LoopbackWebDavServer? server, FuseMount? fuse, BackupMountTreeProvider provider, IDisposable readers, Process? rclone, string description, MountCache cache) : IAsyncDisposable
    {
        public string Folder { get; } = folder;
        public string Description { get; } = description;
        public bool ThroughFuse => fuse is not null;
        private readonly CancellationTokenSource _closing = new();

        /// <summary>Ends once the folder is no longer mounted: true when it was
        /// ejected (in Finder or Files, or by its server ending), false when
        /// Backspace unmounts it.</summary>
        public async Task<bool> EjectedAsync()
        {
            try
            {
                var ended = fuse?.Ended ?? rclone?.WaitForExitAsync(_closing.Token);
                if (!OperatingSystem.IsMacOS()) await (ended ?? Task.Delay(Timeout.Infinite, _closing.Token)).WaitAsync(_closing.Token).ConfigureAwait(false);
                // macOS's WebDAV client is no process of ours: looked at in the
                // kernel's list, which asks nothing of the mount itself.
                else while (ended is not { IsCompleted: true } && IsMountPoint(Folder))
                    await Task.Delay(EjectLook, _closing.Token).ConfigureAwait(false);
                return !_closing.IsCancellationRequested;
            }
            catch (OperationCanceledException) { return false; }
        }

        public async ValueTask DisposeAsync()
        {
            _closing.Cancel();
            if (fuse is not null) await Task.Run(fuse.Dispose).ConfigureAwait(false);
            else
            {
                try { Unmount(Folder); }
                catch (Exception ex) { _log.Warning(ex, "Unmounting {Folder} failed", Folder); }
            }
            if (rclone is not null)
            {
                try { if (!rclone.WaitForExit(5000)) rclone.Kill(); } catch (InvalidOperationException) { }
                rclone.Dispose();
            }
            if (server is not null) await server.DisposeAsync().ConfigureAwait(false);
            provider.Dispose();
            readers.Dispose();
            cache.Dispose();
            try { Directory.Delete(Folder); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private readonly ConcurrentDictionary<string, Mounted> _byBackupId = new();

    /// <summary>How often a Mac's list of mounts is looked at while a backup is
    /// open as a folder.</summary>
    internal static TimeSpan EjectLook = TimeSpan.FromSeconds(10);

    /// <summary>A folder ejected in Finder or Files stayed open here: the
    /// backup's card said so, and cleanups waited for it until Backspace quit
    /// (review, 28 December 2026, U463).</summary>
    private async Task ForgetWhenEjectedAsync(string backupId, Mounted mount)
    {
        try
        {
            if (!await mount.EjectedAsync().ConfigureAwait(false)) return;
            await _gate.WaitAsync(_shutdown.Token).ConfigureAwait(false);
            try
            {
                if (!_byBackupId.TryRemove(new(backupId, mount))) return;
                _log.Information("{Folder} was ejected", mount.Folder);
                await mount.DisposeAsync().ConfigureAwait(false);
            }
            finally { _gate.Release(); }
            Changed?.Invoke(backupId);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _log.Warning(ex, "Closing the ejected {Folder} failed", mount.Folder); }
    }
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

    /// <summary>Mac: asks before installing FUSE-T. A No is remembered, and
    /// mounting then uses macOS's WebDAV client.</summary>
    public Func<Task<bool>>? RequestFuseTConsent { get; set; }

    /// <summary>Tests: false serves the WebDAV route even where FUSE works.</summary>
    internal static bool UseFuse = true;

    /// <summary>The FUSE library to mount with, installing FUSE-T on a Mac
    /// when the person accepts; null to use the WebDAV route.</summary>
    internal async Task<FuseLibrary?> FuseAsync(string backupId, CancellationToken ct)
    {
        if (!UseFuse) return null;
        if (OperatingSystem.IsMacOS() && !FuseLibrary.Present())
        {
            if (ServiceLocator.Config.Current.Preferences.FuseTDeclined || RequestFuseTConsent is not { } ask) return null;
            bool yes;
            try { yes = await ask().WaitAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.Warning(ex, "The FUSE-T question failed; treated as Not now"); yes = false; }
            if (!yes)
            {
                ServiceLocator.Config.Update(c => c.Preferences.FuseTDeclined = true);
                _log.Information("FUSE-T declined: mounting through macOS's WebDAV client");
                return null;
            }
            try { await FuseTInstaller.InstallAsync(new Progress<string>(t => Report(backupId, t)), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { _log.Information("FUSE-T's password prompt was cancelled: mounting through WebDAV this time"); return null; }
            catch (Exception ex) when (ex is IOException or HttpRequestException or UnauthorizedAccessException)
            {
                _log.Warning(ex, "FUSE-T could not be installed: mounting through WebDAV");
                LastFuseNote = "FUSE-T couldn't be installed (" + ex.Message + "), so this mount uses macOS's WebDAV client.";
                return null;
            }
        }
        var library = FuseLibrary.TryLoad(out var why);
        if (library is null) _log.Information("Mounting through WebDAV: {Why}", why);
        return library;
    }

    /// <summary>Why the last mount didn't use FUSE, when it matters to say.</summary>
    internal string? LastFuseNote { get; private set; }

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
    /// <summary>True when the backup is mounted through FUSE, false through WebDAV, null when not mounted.</summary>
    internal bool? ThroughFuse(string backupId) => _byBackupId.TryGetValue(backupId, out var m) ? m.ThroughFuse : null;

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
            return File.Exists("/sbin/mount_webdav") || FuseLibrary.Present() ? null : "macOS's WebDAV client (/sbin/mount_webdav) is missing on this Mac.";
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
        MountCache? cache = null;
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
            cache = MountCache.Open();
            provider = new BackupMountTreeProvider(ServiceLocator.Engine, backup, destination, target.StorageName, cache.Folder, selection);
            var reading = new Progress(r => Report(backup.Id, ReadingText(r), r.Percent));
            if (await provider.PrepareAsync(reading, ct).ConfigureAwait(false) == 0)
            {
                Cleanup();
                return MountResult.Failed("No snapshots yet. Run a backup first, then come back to mount it.");
            }
            var folder = FreeFolder(MountsRoot, backup.Name, _byBackupId.Values.Select(m => m.Folder));
            if (IsMountPoint(folder)) Unmount(folder); // Left by a Backspace that didn't quit cleanly.
            Directory.CreateDirectory(folder);
            LastFuseNote = null;
            FuseMount? fuse = null;
            if (await FuseAsync(backup.Id, ct).ConfigureAwait(false) is { } library)
            {
                Report(backup.Id, "Opening the folder");
                try { fuse = await FuseMount.MountAsync(library, provider, folder, backup.Name, IsMountPoint, ct).ConfigureAwait(false); }
                catch (IOException ex)
                {
                    // Served through WebDAV instead: the backup still opens.
                    _log.Warning(ex, "FUSE could not mount {Backup}; serving it through WebDAV instead", backup.Name);
                    LastFuseNote = "FUSE couldn't mount it (" + ex.Message + "), so this mount uses " + (OperatingSystem.IsMacOS() ? "macOS's WebDAV client." : "rclone.");
                    if (IsMountPoint(folder)) Unmount(folder);
                }
            }
            Process? rclone = null;
            if (fuse is null)
            {
                server = new LoopbackWebDavServer(provider, withPassword: OperatingSystem.IsMacOS());
                server.Start();
                Report(backup.Id, "Opening the folder");
                rclone = await MountAsync(server, folder, backup.Name, ct).ConfigureAwait(false);
            }
            var mount = new Mounted(folder, server, fuse, provider, readers, rclone, selection.Describe(), cache);
            _byBackupId[backup.Id] = mount;
            _ = ForgetWhenEjectedAsync(backup.Id, mount);
            _log.Information("Mounted {Backup} at {Folder} through {Route}", backup.Name, folder, fuse is not null ? "FUSE (" + fuse.LibraryPath + ")" : "WebDAV");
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
            cache?.Dispose();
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

    /// <summary>The folder to mount it at: named after the backup, with a
    /// number when another backup's mount has that name ("a/b" and "a-b" are
    /// the same as folders: opening one closed the other, U463).</summary>
    internal static string FreeFolder(string root, string backupName, System.Collections.Generic.IEnumerable<string> mounted)
    {
        var used = mounted.ToHashSet(DownloadsRelocation.PathComparer);
        var folder = Path.Combine(root, FolderName(backupName));
        for (var n = 2; used.Contains(folder); n++) folder = Path.Combine(root, $"{FolderName(backupName)} ({n})");
        return folder;
    }

    /// <summary>The backup's name as a folder name.</summary>
    internal static string FolderName(string name)
    {
        var clean = new string(name.Select(c => c is '/' or '\0' or ':' ? '-' : c).ToArray()).Trim().TrimStart('.');
        return clean.Length == 0 ? "Backup" : clean;
    }

    /// <summary>Mounts what <paramref name="server"/> serves at <paramref name="folder"/>
    /// and waits until the system shows it there. Linux returns the rclone
    /// process serving the mount. Other accounts can read a program's
    /// arguments, so the server's secrets are never among them (U438).</summary>
    internal static async Task<Process?> MountAsync(LoopbackWebDavServer server, string folder, string volumeName, CancellationToken ct)
    {
        Process? rclone = null;
        if (OperatingSystem.IsMacOS())
        {
            var (code, output) = await MountWebDavAsync(server, folder, volumeName, ct).ConfigureAwait(false);
            if (code != 0) throw new IOException($"macOS could not mount it (mount_webdav {code}): {output.Trim()}");
        }
        else
        {
            var start = new ProcessStartInfo(AppPaths.RcloneBinary) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var a in new[] { "mount", ":webdav:", folder, "--read-only", "--dir-cache-time", "1000h",
                         // Not --vfs-refresh: reading every folder in the background
                         // as it mounts held a listing during a large copy for
                         // 284 ms and a first visit for 188 ms (GitHub's Linux
                         // machine, 8 December 2026), to save 1 s of a whole walk.
                         "--volname", volumeName, "--config", "" })
                start.ArgumentList.Add(a);
            start.Environment["RCLONE_WEBDAV_URL"] = server.Url; // its --webdav-url
            if (RcloneLogFile is { } log) { start.ArgumentList.Add("--log-level"); start.ArgumentList.Add("DEBUG"); start.ArgumentList.Add("--log-file"); start.ArgumentList.Add(log); }
            else { start.ArgumentList.Add("--log-level"); start.ArgumentList.Add("ERROR"); }
            rclone = Process.Start(start) ?? throw new IOException("rclone did not start.");
            // Read for as long as rclone runs, not just while mounting: a pipe
            // left full would stall it.
            var errors = rclone.StandardError.ReadToEndAsync(CancellationToken.None);
            _ = rclone.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var mountedAt = DateTime.UtcNow;
            try
            {
                while (!IsMountPoint(folder))
                {
                    if (rclone.HasExited) throw new IOException("rclone could not mount it: " + (await errors.ConfigureAwait(false)).Trim());
                    if (DateTime.UtcNow - mountedAt > TimeSpan.FromSeconds(30)) throw new IOException("The folder didn't appear within 30 seconds.");
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }
            }
            // Cancelled too: it went on by itself, serving nothing (U463).
            catch
            {
                try { if (!rclone.HasExited) rclone.Kill(); } catch (InvalidOperationException) { }
                rclone.Dispose();
                throw;
            }
        }
        if (!IsMountPoint(folder)) throw new IOException("The system reported the mount, but the folder doesn't show it.");
        return rclone;
    }

    /// <summary>macOS's client, given the password through an open file, as
    /// macOS's own mounting does (mount_webdav's -a, in Apple's published
    /// source): five lengths in network order, each followed by its text: the
    /// name, the password, and none for the proxy's two and certificates. The
    /// file is private to this account and gone before the client starts.</summary>
    private static async Task<(int Code, string Output)> MountWebDavAsync(LoopbackWebDavServer server, string folder, string volumeName, CancellationToken ct)
    {
        if (server.Password is not { } password)
            return await RunAsync("/sbin/mount_webdav", ct, "-o", "rdonly", "-v", volumeName, server.Url, folder).ConfigureAwait(false);
        var file = Path.Combine(Path.GetTempPath(), "backspace-mount-" + Guid.NewGuid().ToString("N"));
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(file, options))
                await stream.WriteAsync(Credentials(LoopbackWebDavServer.UserName, password), ct).ConfigureAwait(false);
            return await RunAsync("/bin/sh", ct, "-c", "exec 3<>\"$1\" && rm -f \"$1\" && shift && exec /sbin/mount_webdav -a 3 \"$@\"", "sh", file,
                "-o", "rdonly", "-v", volumeName, server.Url, folder).ConfigureAwait(false);
        }
        finally { try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }

    internal static byte[] Credentials(string user, string password)
    {
        using var bytes = new MemoryStream();
        foreach (var part in new[] { user, password, "", "", "" })
        {
            var text = System.Text.Encoding.UTF8.GetBytes(part);
            var length = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(length, (uint)text.Length);
            bytes.Write(length);
            bytes.Write(text);
        }
        return bytes.ToArray();
    }

    /// <summary>Tests: rclone's full log goes to this file.</summary>
    internal static string? RcloneLogFile;

    internal static void Unmount(string folder)
    {
        if (!IsMountPoint(folder)) return;
        var fusermount = OperatingSystem.IsMacOS() ? "" : UnixSounds.OnPath("fusermount3") ? "fusermount3" : "fusermount";
        if (OperatingSystem.IsMacOS()) Run("/sbin/umount", folder);
        else Run(fusermount, "-u", folder);
        // Refused while a terminal or program is in the folder; its server
        // stops next, which left a dead folder mounted (review, 29 December
        // 2026, U463). The FUSE route does the same.
        if (!IsMountPoint(folder)) return;
        if (OperatingSystem.IsMacOS()) Run("/sbin/umount", "-f", folder);
        else Run(fusermount, "-uz", folder);
    }

    /// <summary>A folder with something else mounted on it: its device
    /// differs from its parent's (Linux: listed in /proc/self/mounts).</summary>
    internal static bool IsMountPoint(string folder)
    {
        try
        {
            var full = Path.GetFullPath(folder).TrimEnd('/');
            // macOS: the kernel's list as it stands (MNT_NOWAIT), never asking
            // a mount itself: a stuck network mount holds stat and mount(8)
            // forever (GitHub's Mac, 9 December 2026). /var and /tmp are
            // links to /private/...: the list has the real path.
            if (OperatingSystem.IsMacOS())
                return MacMountPoints().Any(p => p == full || p == "/private" + full);
            // Not whether the folder is there: one whose server was killed
            // answers that it isn't, stays mounted, and that backup couldn't
            // be opened again (U463).
            if (File.Exists("/proc/self/mounts"))
                return File.ReadLines("/proc/self/mounts").Select(l => l.Split(' ')).Any(p => p.Length > 1 && Unescape(p[1]) == full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return false;
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "getfsstat")]
    private static extern int getfsstat_arm64(IntPtr buf, int bufsize, int flags);
    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "getfsstat$INODE64")]
    private static extern int getfsstat_x64(IntPtr buf, int bufsize, int flags);

    /// <summary>macOS: where every file system is mounted, from getfsstat
    /// with MNT_NOWAIT (struct statfs with 64-bit inodes: 2168 bytes,
    /// f_mntonname at 88), which never waits on a mount.</summary>
    internal static System.Collections.Generic.List<string> MacMountPoints() => MacMounts().ConvertAll(m => m.Folder);

    /// <summary>As <see cref="MacMountPoints"/>, with each file system's type
    /// (f_fstypename at 72: "apfs", "smbfs", "nfs").</summary>
    internal static System.Collections.Generic.List<(string Folder, string Type)> MacMounts()
    {
        const int Size = 2168, TypeName = 72, OnName = 88, NoWait = 2;
        var arm = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64;
        int Call(IntPtr b, int n) => arm ? getfsstat_arm64(b, n, NoWait) : getfsstat_x64(b, n, NoWait);
        var result = new System.Collections.Generic.List<(string, string)>();
        var count = Call(IntPtr.Zero, 0);
        if (count <= 0) return result;
        count += 8;
        var buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(count * Size);
        try
        {
            var got = Call(buffer, count * Size);
            for (var i = 0; i < got; i++)
                result.Add((System.Runtime.InteropServices.Marshal.PtrToStringUTF8(buffer + i * Size + OnName) ?? "",
                    System.Runtime.InteropServices.Marshal.PtrToStringUTF8(buffer + i * Size + TypeName) ?? ""));
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer); }
        return result;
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
