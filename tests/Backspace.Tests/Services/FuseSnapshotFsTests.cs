using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Services.Fuse;
using Backspace.Services.Platform.Unix;
using Backspace.Services.WebDav;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U333 (owner, 9 December 2026: "do it extremely [well], failure is
/// not an option"): on macOS and Linux a backup is served as a folder by
/// Backspace itself through FUSE, as WinFsp serves it on Windows. The first
/// tests check the file system's answers on every system; the others mount a
/// real folder (Linux, and a Mac with FUSE-T) and use it as programs do.</summary>
public sealed class FuseSnapshotFsTests
{
    private static (TempWorkspace Ws, string Root) Tree()
    {
        var ws = new TempWorkspace("fuse");
        var root = Path.Combine(ws.Root, "tree");
        Directory.CreateDirectory(Path.Combine(root, "Photos 2026", "été"));
        File.WriteAllText(Path.Combine(root, "Photos 2026", "été", "plage & co.txt"), "0123456789");
        File.WriteAllText(Path.Combine(root, "notes.txt"), "hello");
        var big = new byte[3 * 1024 * 1024 + 17];
        new Random(333).NextBytes(big);
        File.WriteAllBytes(Path.Combine(root, "big.bin"), big);
        return (ws, root);
    }

    [Fact]
    public void Folders_files_and_reads_are_answered_and_writes_refused()
    {
        var (ws, root) = Tree();
        using var workspace = ws;
        using var fs = new FuseSnapshotFs(new DirectorySnapshotTreeProvider(root));

        Assert.Equal(0, fs.GetAttr("/", out var top));
        Assert.True(top!.IsDirectory);
        Assert.Equal(0, fs.GetAttr("/Photos 2026/été/plage & co.txt", out var file));
        Assert.Equal(10, file!.SizeBytes);
        Assert.Equal(-FuseSnapshotFs.ENOENT, fs.GetAttr("/missing.txt", out _));

        Assert.Equal(0, fs.ReadDir("/", out var children));
        Assert.Equal(new[] { "Photos 2026", "big.bin", "notes.txt" }, children.Select(FuseSnapshotFs.Leaf).OrderBy(n => n, StringComparer.Ordinal));
        Assert.Equal(-20, fs.ReadDir("/notes.txt", out _));
        Assert.Equal(-FuseSnapshotFs.ENOENT, fs.ReadDir("/nowhere", out _));

        // Opening for writing, or a folder as a file, is refused.
        Assert.Equal(-FuseSnapshotFs.EROFS, fs.Open("/notes.txt", 1, out _));
        Assert.Equal(-FuseSnapshotFs.EROFS, fs.Open("/notes.txt", 2, out _));
        Assert.Equal(-FuseSnapshotFs.EISDIR, fs.Open("/Photos 2026", 0, out _));
        Assert.Equal(-FuseSnapshotFs.EROFS, fs.Access("/notes.txt", 2));
        Assert.Equal(0, fs.Access("/notes.txt", 4));

        Assert.Equal(0, fs.Open("/Photos 2026/été/plage & co.txt", 0, out var handle));
        var buffer = new byte[64];
        Assert.Equal(4, fs.Read(handle, buffer.AsSpan(0, 4), 3));
        Assert.Equal("3456", Encoding.ASCII.GetString(buffer, 0, 4));
        // Past the end: only what's there; at the end: nothing.
        Assert.Equal(2, fs.Read(handle, buffer, 8));
        Assert.Equal(0, fs.Read(handle, buffer, 10));
        Assert.Equal(-FuseSnapshotFs.EINVAL, fs.Read(handle, buffer, -1));
        Assert.Equal(1, fs.OpenCount);
        Assert.Equal(0, fs.Release(handle));
        Assert.Equal(0, fs.OpenCount);
        Assert.Equal(-FuseSnapshotFs.EBADF, fs.Read(handle, buffer, 0));
    }

    [Fact]
    public void A_large_file_read_in_pieces_from_many_threads_comes_out_whole()
    {
        var (ws, root) = Tree();
        using var workspace = ws;
        using var fs = new FuseSnapshotFs(new DirectorySnapshotTreeProvider(root));
        var original = File.ReadAllBytes(Path.Combine(root, "big.bin"));
        Assert.Equal(0, fs.Open("/big.bin", 0, out var handle));
        var copy = new byte[original.Length];
        const int piece = 128 * 1024;
        Parallel.For(0, (original.Length + piece - 1) / piece, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            var offset = (long)i * piece;
            var read = fs.Read(handle, copy.AsSpan((int)offset, (int)Math.Min(piece, original.Length - offset)), offset);
            Assert.Equal((int)Math.Min(piece, original.Length - offset), read);
        });
        Assert.Equal(original, copy);
    }

    [Fact]
    public void Options_are_read_only_and_a_name_cannot_add_an_option()
    {
        var linux = FuseMount.Options(mac: false, "ignored");
        Assert.StartsWith("ro,", linux);
        Assert.Contains("auto_unmount", linux);
        Assert.Contains("kernel_cache", linux);
        var mac = FuseMount.Options(mac: true, "Docs,allow_other\\x");
        Assert.StartsWith("ro,", mac);
        Assert.Contains("volname=Docs allow_other x,", mac);
        Assert.DoesNotContain("auto_unmount", mac);
        Assert.Equal(1, mac.Split(',').Count(o => o.StartsWith("volname=", StringComparison.Ordinal)));
        Assert.DoesNotContain(",allow_other", mac);
        // FUSE-T reads in 1 MiB requests (FuseTuningTests); Linux has no such option.
        Assert.EndsWith("," + FuseMount.MacTuning, mac);
        Assert.Contains("rwsize=", FuseMount.MacTuning);
        Assert.DoesNotContain("rwsize", linux);
    }

    [Fact]
    public void The_fuse_t_package_is_checked_again_as_root_before_installing()
    {
        var script = FuseTInstaller.RootScript("/tmp/it's here/fuse-t.pkg");
        Assert.Contains("'/tmp/it'\\''s here/fuse-t.pkg'", script);
        Assert.Contains(FuseTInstaller.Sha256, script);
        // The check comes before the install, and a failed check stops it.
        Assert.True(script.IndexOf("shasum", StringComparison.Ordinal) < script.IndexOf("installer", StringComparison.Ordinal));
        Assert.Contains("-c - >/dev/null && /usr/sbin/installer", script);
    }

    // ---- a real mount ----

    /// <summary>FUSE on this machine, installing FUSE-T on GitHub's Mac (with
    /// the installer Backspace uses, its password prompt answered by sudo).</summary>
    internal static async Task<FuseLibrary?> FuseOrSkipAsync()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("Windows mounts through WinFsp.");
        await InstallFuseTOnGitHubAsync();
        var library = FuseLibrary.TryLoad(out var why);
        if (library is null) Assert.Skip(why ?? "No FUSE here.");
        return library;
    }

    private static readonly SemaphoreSlim Installing = new(1, 1);

    /// <summary>GitHub's Mac: FUSE-T, installed once by Backspace's installer.</summary>
    internal static async Task InstallFuseTOnGitHubAsync()
    {
        if (!OperatingSystem.IsMacOS() || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") return;
        await Installing.WaitAsync();
        try
        {
            if (FuseLibrary.Present()) return;
            FuseTInstaller.RunAsRoot = script =>
            {
                var (code, output) = UnixBackgroundService.Run("/usr/bin/sudo", ["-n", "/bin/sh", "-c", script], TimeSpan.FromMinutes(5));
                return code == 0 ? Task.CompletedTask : throw new IOException("installer: " + output);
            };
            try { await FuseTInstaller.InstallAsync(null, CancellationToken.None); }
            finally { FuseTInstaller.RunAsRoot = null; }
            // FUSE-T's own log, in detail, for the hang diagnostics below.
            UnixBackgroundService.Run("/usr/bin/sudo", ["-n", "/usr/bin/sed", "-i", "", "-e", "s/^;debug=false/debug=true/",
                "/Library/Application Support/fuse-t/cfg/fuse-t.ini"], TimeSpan.FromSeconds(20));
        }
        finally { Installing.Release(); }
    }

    [Fact]
    public void Mac_mount_points_are_read_without_waiting_on_any_mount()
    {
        if (!OperatingSystem.IsMacOS()) Assert.Skip("macOS only.");
        var points = UnixSnapshotMountRegistry.MacMountPoints();
        Assert.Contains("/", points);
        Assert.Contains("/System/Volumes/Data", points);
        Assert.False(UnixSnapshotMountRegistry.IsMountPoint(Path.GetTempPath()));
    }

    [Fact]
    public async Task A_real_mount_lists_reads_refuses_writes_and_unmounts()
    {
        using var dog = Watchdog("real-mount", TimeSpan.FromMinutes(7));
        var library = await FuseOrSkipAsync();
        var (ws, root) = Tree();
        using var workspace = ws;
        var folder = Path.Combine(ws.Root, "mounted");
        Directory.CreateDirectory(folder);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        FuseMount mount;
        try { mount = await FuseMount.MountAsync(library!, new DirectorySnapshotTreeProvider(root), folder, "FUSE test", UnixSnapshotMountRegistry.IsMountPoint, cancel.Token); }
        catch (Exception) { SaveDiagnostics("real-mount-failed"); throw; }
        try
        {
            Assert.True(UnixSnapshotMountRegistry.IsMountPoint(folder));
            // FUSE-T's fuse_mount set SIGCHLD to its default, after which .NET
            // never saw a started process end (U333): one still must.
            var echo = UnixBackgroundService.Run("/bin/echo", new[] { "still" }, TimeSpan.FromSeconds(15));
            Assert.Equal((0, "still"), (echo.Code, echo.Output.Trim()));
            Assert.Equal(new[] { "Photos 2026" }, Directory.GetDirectories(folder).Select(Path.GetFileName));
            Assert.Equal(new[] { "big.bin", "notes.txt" }, Directory.GetFiles(folder).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal));
            Assert.Equal("0123456789", Cat(Path.Combine(folder, "Photos 2026", "été", "plage & co.txt")));
            Assert.Equal(File.ReadAllBytes(Path.Combine(root, "big.bin")), File.ReadAllBytes(Path.Combine(folder, "big.bin")));
            var info = new FileInfo(Path.Combine(folder, "notes.txt"));
            Assert.Equal(5, info.Length);
            Assert.Equal(File.GetLastWriteTimeUtc(Path.Combine(root, "notes.txt")), info.LastWriteTimeUtc, TimeSpan.FromSeconds(1));

            // Nothing can be written, made or removed.
            Assert.ThrowsAny<Exception>(() => File.WriteAllText(Path.Combine(folder, "new.txt"), "x"));
            Assert.ThrowsAny<Exception>(() => File.AppendAllText(Path.Combine(folder, "notes.txt"), "x"));
            Assert.ThrowsAny<Exception>(() => File.Delete(Path.Combine(folder, "notes.txt")));
            Assert.ThrowsAny<Exception>(() => Directory.CreateDirectory(Path.Combine(folder, "new folder")));
            Assert.Equal("hello", File.ReadAllText(Path.Combine(root, "notes.txt")));
            Assert.False(File.Exists(Path.Combine(root, "new.txt")));
        }
        finally { mount.Dispose(); }
        Assert.False(UnixSnapshotMountRegistry.IsMountPoint(folder));
        Assert.Empty(Directory.GetFileSystemEntries(folder));
    }

    [Fact]
    public async Task A_folder_in_use_still_unmounts_and_two_mounts_run_side_by_side()
    {
        using var dog = Watchdog("in-use", TimeSpan.FromMinutes(7));
        var library = await FuseOrSkipAsync();
        var (ws, root) = Tree();
        using var workspace = ws;
        var first = Directory.CreateDirectory(Path.Combine(ws.Root, "first")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(ws.Root, "second")).FullName;
        using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        Task<FuseMount> MountSecond() => FuseMount.MountAsync(library!, new DirectorySnapshotTreeProvider(Path.Combine(root, "Photos 2026")), second, "Second", UnixSnapshotMountRegistry.IsMountPoint, cancel.Token);
        var a = await FuseMount.MountAsync(library!, new DirectorySnapshotTreeProvider(root), first, "First", UnixSnapshotMountRegistry.IsMountPoint, cancel.Token);
        FuseMount? b = null;
        if (library!.IsMac)
        {
            // FUSE-T shares one mount's server between all of a program's
            // mounts: a second is refused (the registry serves it through
            // WebDAV) and the first is left untouched.
            var refused = await Assert.ThrowsAsync<IOException>(MountSecond);
            Assert.Contains(FuseMount.MacBusy, refused.Message);
            Assert.False(UnixSnapshotMountRegistry.IsMountPoint(second));
        }
        else b = await MountSecond();
        try
        {
            Assert.Equal("hello", File.ReadAllText(Path.Combine(first, "notes.txt")));
            if (b is not null) Assert.Equal("0123456789", File.ReadAllText(Path.Combine(second, "été", "plage & co.txt")));
            // A program keeps a file of the first open, and its folder as its
            // working folder, while Backspace unmounts it (Quit does this).
            var holder = Hold(Path.Combine(first, "Photos 2026"), "notes.txt");
            try
            {
                var sw = Stopwatch.StartNew();
                a.Dispose();
                Assert.True(sw.Elapsed < TimeSpan.FromSeconds(25), $"Unmounting a folder in use took {sw.Elapsed}.");
                Assert.False(UnixSnapshotMountRegistry.IsMountPoint(first));
            }
            finally { try { holder.Kill(); } catch (InvalidOperationException) { } holder.Dispose(); }
            // The other mount is untouched; on a Mac the next one mounts now.
            b ??= await MountSecond();
            Assert.Equal("0123456789", File.ReadAllText(Path.Combine(second, "été", "plage & co.txt")));
        }
        finally { a.Dispose(); b?.Dispose(); }
        Assert.False(UnixSnapshotMountRegistry.IsMountPoint(second));
    }

    /// <summary>A separate program reading a file, as the file manager would.</summary>
    private static string Cat(string path)
    {
        var start = new ProcessStartInfo("/bin/cat") { UseShellExecute = false, RedirectStandardOutput = true };
        start.ArgumentList.Add(path);
        using var cat = Process.Start(start)!;
        var text = cat.StandardOutput.ReadToEnd();
        cat.WaitForExit();
        Assert.Equal(0, cat.ExitCode);
        return text;
    }

    /// <summary>A program working in <paramref name="folder"/> with one of
    /// its files open (tail waits on it).</summary>
    private static Process Hold(string folder, string file)
    {
        var start = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, WorkingDirectory = folder, RedirectStandardOutput = true };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("exec /usr/bin/tail -f ../" + file);
        var p = Process.Start(start)!;
        Thread.Sleep(500);
        return p;
    }

    /// <summary>A test that hasn't finished by <paramref name="after"/> saves
    /// what every thread is doing (macOS: sample; Linux: the kernel stacks),
    /// the mounts, processes and app log among the uploaded artifacts, then
    /// ends the test run: a FUSE call stuck in the kernel is otherwise only
    /// "15 minutes without output" (GitHub's Mac, 9 December 2026).</summary>
    internal static IDisposable Watchdog(string name, TimeSpan after)
    {
        return new Timer(_ =>
        {
            try { SaveDiagnostics(name); }
            finally { Environment.FailFast(name + " hung for " + after + "; diagnostics saved under artifacts/scenarios/fuse-diagnostics."); }
        }, null, after, Timeout.InfiniteTimeSpan);
    }

    /// <summary>What the system shows now, among the uploaded artifacts.
    /// Each command has a short limit: a stuck mount can hold any of them.</summary>
    internal static void SaveDiagnostics(string name)
    {
        var dir = Path.Combine(Backspace.Tests.Scenarios.ScenarioContext.ResolveArtifactsRoot(), "fuse-diagnostics", name);
        Directory.CreateDirectory(dir);
        void Save(string file, string program, params string[] args)
        {
            try { File.WriteAllText(Path.Combine(dir, file), UnixBackgroundService.Run(program, args, TimeSpan.FromSeconds(25)).Output); }
            catch (Exception ex) { File.WriteAllText(Path.Combine(dir, file), ex.ToString()); }
        }
        var pid = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (OperatingSystem.IsMacOS())
        {
            File.WriteAllLines(Path.Combine(dir, "mounts-nowait.txt"), UnixSnapshotMountRegistry.MacMountPoints());
            Save("sw_vers.txt", "/usr/bin/sw_vers");
            Save("ps.txt", "/bin/ps", "-axww", "-o", "pid,ppid,stat,command");
            Save("sample.txt", "/usr/bin/sudo", "-n", "/usr/bin/sample", pid, "2");
            Save("syslog.txt", "/usr/bin/log", "show", "--last", "8m", "--style", "compact", "--predicate",
                "process CONTAINS \"nfs\" OR process CONTAINS \"fuse\" OR eventMessage CONTAINS[c] \"fuse\" OR eventMessage CONTAINS[c] \"nfs\"");
            Save("fuse-t-logs.txt", "/bin/sh", "-c", "for f in \"$HOME/Library/Logs/fuse-t\"/*; do echo \"== $f\"; tail -c 200000 \"$f\"; done; cat '/Library/Application Support/fuse-t/cfg/fuse-t.ini'");
        }
        else
        {
            Save("stacks.txt", "/bin/sh", "-c", "for t in /proc/" + pid + "/task/*; do echo \"== $t $(cat $t/comm)\"; sudo -n cat $t/stack 2>&1; done");
            Save("mount.txt", "/bin/cat", "/proc/self/mounts");
            Save("ps.txt", "/bin/ps", "-axww", "-o", "pid,ppid,stat,wchan,command");
        }
        try { foreach (var log in Directory.EnumerateFiles(Backspace.Services.AppPaths.AppLogsDir)) File.Copy(log, Path.Combine(dir, Path.GetFileName(log)), true); }
        catch (Exception) { }
    }
}
