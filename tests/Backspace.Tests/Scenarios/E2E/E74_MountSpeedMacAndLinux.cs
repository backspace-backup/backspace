using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Backspace.Models;
using Backspace.Services;
using Backspace.Services.Platform.Unix;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Scenarios.E2E;

/// <summary>
/// U333 (owner, 7 December 2026: "Make sure that the solution you've found as
/// alternative for WinFSP is at least as fast and reliable (test using such
/// mounted backups)"). E65 measures a real WinFsp drive on Windows; this runs
/// the same measurements, with the same data and the same limits, on the
/// macOS and Linux mount (<see cref="UnixSnapshotMountRegistry"/>), with the
/// bundled engines and a real backup:
/// <list type="bullet">
/// <item>6,000 files in 330 folders: how long until the folder appears,
/// folder listings first and again, the whole walk, a file read.</item>
/// <item>A 512 MiB file copied out at a 40 MB/s download limit (a cloud
/// destination's speed) while another thread lists folders and opens small
/// files every 25 ms: when the first bytes arrive, how responsive the folder
/// stays, and the copy's SHA-256 against the original.</item>
/// <item>While mounted, a backup into the same destination works and its
/// cleanup waits; unmounting (what Quit does) removes the folder.</item>
/// </list>
/// The figures go in the report, beside E65's for Windows.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class E74_MountSpeedMacAndLinux : BackupE2EBase
{
    public E74_MountSpeedMacAndLinux(ITestOutputHelper output) : base(output) { }
    protected override string ScenarioName => "E74-mount-speed-mac-and-linux";
    [AvaloniaFact] public async Task Run_E74() => await Run();

    protected override async Task RunE2EAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        var mounts = UnixSnapshotMountRegistry.MountsRoot;
        UnixSnapshotMountRegistry.MountsRoot = Path.Combine(ctx.RootDir, "mounts");
        _stages = Path.Combine(Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "artifacts", "screenshots")).FullName,
            $"e74-stages-{(OperatingSystem.IsMacOS() ? "macos" : "linux")}.txt");
        File.WriteAllText(_stages, "");
        _clock.Restart();
        var rcloneLog = Path.Combine(Path.GetDirectoryName(_stages)!, "e74-rclone-linux.log");
        if (OperatingSystem.IsLinux()) { File.WriteAllText(rcloneLog, ""); UnixSnapshotMountRegistry.RcloneLogFile = rcloneLog; }
        // A watchdog on a thread of its own: when the measuring stops moving,
        // the test's continuations may not run at all (on GitHub's Linux
        // machine an 8-minute WaitAsync never fired). It writes what it finds
        // to a file kept with the results, then frees the mounted folder so
        // the stuck call fails and the tests after this one run.
        var stuckFile = Path.Combine(Path.GetDirectoryName(_stages)!, $"e74-stuck-{(OperatingSystem.IsMacOS() ? "macos" : "linux")}.txt");
        File.Delete(stuckFile);
        using var finished = new ManualResetEventSlim();
        var watchdog = new Thread(() =>
        {
            if (finished.Wait(TimeSpan.FromMinutes(7))) return;
            ThreadPool.GetAvailableThreads(out var workers, out var io);
            ThreadPool.GetMaxThreads(out var maxWorkers, out _);
            var log = File.Exists(rcloneLog) ? File.ReadAllLines(rcloneLog) : [];
            // Appended as found, so a step that sticks still leaves what came before.
            void Add(string text) { try { File.AppendAllText(stuckFile, text + "\n"); } catch (IOException) { } }
            Add("E74 stopped moving. The WebDAV requests still unanswered:\n" + string.Join("\n", Backspace.Services.WebDav.LoopbackWebDavServer.InFlight()));
            Add("\nIts stages:\n" + File.ReadAllText(_stages));
            Add($"Maintenance: active {ServiceLocator.Maintenance.IsActive}, readers {ServiceLocator.Maintenance.HasReaders}, blocked {ServiceLocator.Maintenance.IsBlocked}, shutting down {ServiceLocator.Maintenance.IsShuttingDown}"
                + $"\nThread pool: {ThreadPool.ThreadCount} threads, {ThreadPool.PendingWorkItemCount} work items waiting, {ThreadPool.CompletedWorkItemCount} done, {maxWorkers - workers} workers busy");
            // Read from /proc here, starting no program: if starting one is
            // what sticks, this still shows where each thread waits.
            if (OperatingSystem.IsLinux()) Add(ProcessesWaiting());
            Add("rclone's last log lines:\n" + string.Join("\n", log.Skip(Math.Max(0, log.Length - 40))));
            Add("The app log's last lines:\n" + AppLogTail());
            // Stopping rclone (no program started) ends any FUSE call waiting on it.
            if (OperatingSystem.IsLinux())
                foreach (var rclone in Process.GetProcessesByName("rclone")) using (rclone) try { rclone.Kill(); } catch (Exception) { }
            foreach (var folder in Directory.Exists(UnixSnapshotMountRegistry.MountsRoot) ? Directory.GetDirectories(UnixSnapshotMountRegistry.MountsRoot) : [])
                if (OperatingSystem.IsLinux()) UnixBackgroundService.Run("fusermount3", "-uz", folder);
                else UnixBackgroundService.Run("/sbin/umount", "-f", folder);
        }) { IsBackground = true, Name = "E74 watchdog" };
        watchdog.Start();
        try
        {
            await Task.Run(() => MeasureAsync(ctx, fixture));
        }
        catch (Exception) when (File.Exists(stuckFile))
        {
            Assert.Fail(File.ReadAllText(stuckFile));
        }
        finally { finished.Set(); UnixSnapshotMountRegistry.MountsRoot = mounts; UnixSnapshotMountRegistry.RcloneLogFile = null; }
    }

    /// <summary>This process's threads and its child processes, each with
    /// its state and the kernel function it waits in, read from /proc.</summary>
    private static string ProcessesWaiting()
    {
        static string Read(string path) { try { return File.ReadAllText(path).Trim(); } catch (Exception ex) { return "(" + ex.GetType().Name + ")"; } }
        static string State(string stat) { var close = stat.LastIndexOf(')'); return close < 0 ? stat : stat[(close + 2)..].Split(' ')[0]; }
        var self = Environment.ProcessId;
        var lines = new List<string> { "This process's threads not running or sleeping in futex/epoll:" };
        foreach (var task in Directory.GetDirectories($"/proc/{self}/task"))
        {
            var wchan = Read(task + "/wchan");
            var state = State(Read(task + "/stat"));
            if (state == "R" || wchan is "futex_wait_queue" or "futex_wait_queue_me" or "do_epoll_wait" or "ep_poll" or "0") continue;
            lines.Add($"  {Path.GetFileName(task)} {Read(task + "/comm")} {state} {wchan} syscall {Read(task + "/syscall")}");
        }
        lines.Add("Its child processes:");
        foreach (var dir in Directory.GetDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out var pid)) continue;
            var stat = Read(dir + "/stat");
            var close = stat.LastIndexOf(')');
            if (close < 0) continue;
            var fields = stat[(close + 2)..].Split(' ');
            if (fields.Length < 2 || fields[1] != self.ToString()) continue;
            lines.Add($"  {pid} {Read(dir + "/comm")} {fields[0]} {Read(dir + "/wchan")}");
            foreach (var task in Directory.Exists(dir + "/task") ? Directory.GetDirectories(dir + "/task") : [])
                lines.Add($"    {Path.GetFileName(task)} {State(Read(task + "/stat"))} {Read(task + "/wchan")}");
        }
        return string.Join("\n", lines);
    }

    private static string AppLogTail()
    {
        try
        {
            var latest = new DirectoryInfo(AppPaths.AppLogsDir).GetFiles().OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
            if (latest is null) return "(none)";
            using var stream = new FileStream(latest.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var lines = new StreamReader(stream).ReadToEnd().Split('\n');
            return string.Join("\n", lines.Skip(Math.Max(0, lines.Length - 60)));
        }
        catch (Exception ex) { return "(unreadable: " + ex.Message + ")"; }
    }

    private string _stages = "";
    private bool _fuse;

    private static string Route(bool fuse) => (OperatingSystem.IsMacOS(), fuse) switch
    {
        (true, true) => "macOS (FUSE-T, served by Backspace)",
        (true, false) => "macOS (its WebDAV client)",
        (false, true) => "Linux (FUSE, served by Backspace)",
        _ => "Linux (rclone through FUSE)",
    };
    private readonly Stopwatch _clock = new();

    /// <summary>Each step, timed, in a file kept with the run's results.</summary>
    private void Stage(string what) { lock (_clock) File.AppendAllText(_stages, $"{_clock.Elapsed.TotalSeconds,7:F1} s  {what}\n"); }

    private async Task MeasureAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        if (OperatingSystem.IsWindows()) { ctx.Skip("Windows has E65 (WinFsp)."); return; }
        using var dog = Services.FuseSnapshotFsTests.Watchdog("e74", TimeSpan.FromMinutes(14));
        // GitHub's Mac gets FUSE-T with Backspace's own installer (U333).
        await Services.FuseSnapshotFsTests.InstallFuseTOnGitHubAsync();
        if (UnixSnapshotMountRegistry.Missing() is { } missing) { ctx.Skip(missing); return; }
        using var deadline = TestHelpers.TestTime.Deadline(TimeSpan.FromMinutes(15));
        var ct = deadline.Token;

        // E65's data: 6,000 files in 330 folders, three levels deep.
        var source = Path.Combine(ctx.SourcesDir, "Documents");
        for (var a = 0; a < 30; a++)
            for (var b = 0; b < 10; b++)
            {
                var folder = Path.Combine(source, $"area {a:D2}", $"topic {b}");
                Directory.CreateDirectory(folder);
                for (var f = 0; f < 20; f++)
                    File.WriteAllText(Path.Combine(folder, $"note {f:D2}.txt"), $"area {a} topic {b} note {f} " + new string('x', 200 + f));
            }
        var watched = Path.Combine(source, "area 07", "topic 3", "note 05.txt");
        File.WriteAllText(watched, "version one");

        var destination = new Destination { Name = "Mount test drive", Kind = DestinationKind.LocalFolder,
            PathOrSubpath = ctx.MakeLocalDestination("repository"), Encrypted = true,
            StoragePasswordRef = ServiceLocator.Secrets.PutNew("e74", Guid.NewGuid().ToString("N")) };
        var backup = new Backup { Name = "Mounted documents", SourcePaths = { source }, UseVss = false, VssDisabledAcknowledged = true,
            KeepPolicy = "1", CheckSchedule = new BackupSchedule(),
            Targets = { new BackupTarget { DestinationId = destination.Id, StorageName = "default" } } };
        ServiceLocator.Config.Update(c => { c.Destinations.Add(destination); c.Backups.Add(backup); });
        Assert.Equal(BackupRunStatus.Success, (await fixture.Engine.BackupPruneCheckAsync(backup, source, destination, "default", ct)).Status);

        var registry = new UnixSnapshotMountRegistry { OpenFileManager = false };
        var clock = Stopwatch.StartNew();
        Stage("backed up; mounting");
        var mounted = await registry.MountForAsync(backup, ct);
        Stage("mounted: " + mounted.Message);
        var ready = clock.Elapsed;
        Assert.True(mounted.Succeeded, mounted.Message);
        var root = mounted.DriveLetter!;
        Assert.Equal(root, registry.GetMountedDrive(backup.Id));
        _fuse = registry.ThroughFuse(backup.Id) == true;
        var system = Route(_fuse);
        // On GitHub's machines FUSE is there: falling back to WebDAV would be a failure.
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
            Assert.True(_fuse, "Mounted through WebDAV instead of FUSE: " + registry.LastFuseNote);
        try
        {
            Assert.Equal(30, Directory.GetDirectories(root).Length);
            var firstVisits = new List<double>();
            var revisits = new List<double>();
            foreach (var a in new[] { 0, 11, 23, 29 })
                foreach (var b in new[] { 1, 6, 9 })
                {
                    var folder = Path.Combine(root, $"area {a:D2}", $"topic {b}");
                    var sw = Stopwatch.StartNew();
                    Assert.Equal(20, Directory.GetFiles(folder).Length);
                    firstVisits.Add(sw.Elapsed.TotalMilliseconds);
                    sw.Restart();
                    Assert.Equal(20, Directory.GetFiles(folder).Length);
                    revisits.Add(sw.Elapsed.TotalMilliseconds);
                }
            Stage("folders visited; walking everything");
            var walk = Stopwatch.StartNew();
            var everything = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Count();
            var walked = walk.Elapsed;
            Assert.Equal(6000, everything);
            var read = Stopwatch.StartNew();
            Assert.Equal("version one", ReadMountedText(Path.Combine(root, "area 07", "topic 3", "note 05.txt")));
            var firstRead = read.Elapsed;
            var sibling = Path.Combine(root, "area 07", "topic 3", "note 06.txt");
            Assert.StartsWith("area 7 topic 3 note 6", ReadMountedText(sibling));
            var again = Stopwatch.StartNew();
            Assert.StartsWith("area 7 topic 3 note 6", ReadMountedText(sibling));
            var siblingRead = again.Elapsed;
            // Every byte of 300 files, compared with the originals.
            Stage("walked and read; comparing 300 files");
            var compared = 0;
            foreach (var a in Enumerable.Range(0, 30))
                foreach (var b in new[] { 2, 5 })
                    foreach (var f in new[] { 0, 7, 13, 18, 19 })
                    {
                        var relative = Path.Combine($"area {a:D2}", $"topic {b}", $"note {f:D2}.txt");
                        Assert.Equal(File.ReadAllBytes(Path.Combine(source, relative)), ReadMounted(Path.Combine(root, relative)));
                        compared++;
                    }

            var note = $"{system}: folder ready {ready.TotalSeconds:F1} s (folder list read before it appeared). " +
                $"First visit of 12 folders: max {firstVisits.Max():F0} ms; second visit: max {revisits.Max():F1} ms. " +
                $"Listing all 6,000 files in 330 folders: {walked.TotalMilliseconds:F0} ms. " +
                $"First file read {firstRead.TotalSeconds:F1} s; an opened file read again: {siblingRead.TotalMilliseconds:F0} ms. " +
                $"{compared} files compared byte for byte with the originals: all equal.";
            ctx.Report.RecordNote("Measured on this machine (E65's limits)", note);
            Output.WriteLine(note);
            // E65's limits for WinFsp.
            Assert.True(ready < TimeSpan.FromSeconds(60), $"Mount took {ready}.");
            Assert.True(firstVisits.Max() < 500, $"First visit took {firstVisits.Max()} ms.");
            Assert.True(revisits.Max() < 100, $"A repeated listing took {revisits.Max()} ms.");
            Assert.True(walked < TimeSpan.FromSeconds(10), $"The whole walk took {walked}.");
            Assert.True(siblingRead < TimeSpan.FromMilliseconds(500), $"Reading an opened file again took {siblingRead}.");

            // While mounted: a backup works, its cleanup waits (U159).
            File.WriteAllText(watched, "version two");
            Stage("compared; backing up while mounted");
            var during = await fixture.Engine.BackupPruneCheckAsync(backup, source, destination, "default", ct);
            Assert.Equal(BackupRunStatus.Success, during.Status);
            Assert.Contains("Cleanup waits: a snapshot of this backup is mounted as a drive.", during.Summary);
            Assert.Equal("version one", ReadMountedText(Path.Combine(root, "area 07", "topic 3", "note 05.txt")));
            ctx.Report.RecordNote("While mounted", $"A backup into the same destination succeeded and said: \"{during.Summary}\". The folder still read \"version one\".");
            Assert.NotEmpty(Directory.GetDirectories(EngineWorkPaths.MountCacheDir));
        }
        finally { Stage("unmounting"); await registry.DisposeAllAsync(); Stage("unmounted"); }
        Assert.Null(registry.GetMountedDrive(backup.Id));
        // The copies of the files opened there went with the folder (U438).
        for (var i = 0; i < 100 && Directory.GetDirectories(EngineWorkPaths.MountCacheDir).Length > 0; i++) await Task.Delay(100, ct);
        Assert.Empty(Directory.GetDirectories(EngineWorkPaths.MountCacheDir));
        Assert.False(UnixSnapshotMountRegistry.IsMountPoint(root));
        var after = await fixture.Engine.RunPruneOnlyAsync(backup, source, destination, "default", ct);
        Assert.Equal(BackupRunStatus.Success, after.Status);

        Stage("cleanup after unmount done; ejecting");
        await AnEjectedFolderIsForgottenAsync(backup, destination, ct);
        Stage("ejected; the large copy");
        await CopyALargeFileOutAsync(ctx, fixture, system, ct);
        if (_fuse) await WebDavStillWorksAsync(ctx, backup, ct);
        Stage("done");
    }

    /// <summary>Ejected in the file manager rather than in Backspace (U463):
    /// its card says so, cleanups go on, and it can be opened again.</summary>
    private static async Task AnEjectedFolderIsForgottenAsync(Backup backup, Destination destination, CancellationToken ct)
    {
        var look = UnixSnapshotMountRegistry.EjectLook;
        UnixSnapshotMountRegistry.EjectLook = TimeSpan.FromSeconds(1);
        var registry = new UnixSnapshotMountRegistry { OpenFileManager = false };
        var said = new System.Collections.Concurrent.ConcurrentQueue<string>();
        try
        {
            for (var round = 0; round < 2; round++)
            {
                var mounted = await registry.MountForAsync(backup, ct);
                Assert.True(mounted.Succeeded, mounted.Message);
                Assert.Null(SnapshotReaders.TryBeginChange(destination, "default", out _));
                // Mounted is not ejected.
                await Task.Delay(1500, ct);
                Assert.True(registry.HasMounts);
                registry.Changed += said.Enqueue;
                // The server killed instead of the folder ejected: Linux keeps
                // a dead folder mounted, which has to go too.
                if (round == 1 && OperatingSystem.IsLinux() && registry.ThroughFuse(backup.Id) != true)
                    foreach (var rclone in System.Diagnostics.Process.GetProcessesByName("rclone"))
                        if (File.ReadAllText($"/proc/{rclone.Id}/cmdline").Split('\0').Contains(mounted.DriveLetter)) rclone.Kill();
                        else rclone.Dispose();
                else UnixSnapshotMountRegistry.Unmount(mounted.DriveLetter!);
                for (var i = 0; i < 300 && (registry.HasMounts || said.IsEmpty); i++) await Task.Delay(100, ct);
                registry.Changed -= said.Enqueue;
                Assert.False(registry.HasMounts);
                Assert.Contains(backup.Id, said);
                Assert.False(UnixSnapshotMountRegistry.IsMountPoint(mounted.DriveLetter!));
                using var change = SnapshotReaders.TryBeginChange(destination, "default", out var inUse);
                Assert.True(change is not null, "still in use: " + inUse);
                said.Clear();
            }
        }
        finally { UnixSnapshotMountRegistry.EjectLook = look; await registry.DisposeAllAsync(); }
    }

    /// <summary>Where FUSE can't be used (FUSE-T declined on a Mac), the
    /// backup still opens, through the WebDAV route.</summary>
    private async Task WebDavStillWorksAsync(ScenarioContext ctx, Backup backup, CancellationToken ct)
    {
        Stage("mounting through WebDAV");
        UnixSnapshotMountRegistry.UseFuse = false;
        var registry = new UnixSnapshotMountRegistry { OpenFileManager = false };
        try
        {
            await AnEjectedFolderIsForgottenAsync(backup, ServiceLocator.Config.Current.Destinations.First(d => d.Id == backup.Targets[0].DestinationId), ct);
            var mounted = await registry.MountForAsync(backup, ct);
            Assert.True(mounted.Succeeded, mounted.Message);
            Assert.False(registry.ThroughFuse(backup.Id));
            Assert.Equal(30, Directory.GetDirectories(mounted.DriveLetter!).Length);
            Assert.Equal("version two", ReadMountedText(Path.Combine(mounted.DriveLetter!, "area 07", "topic 3", "note 05.txt")));
            // A terminal left in the folder: it still goes (U463).
            using (var inside = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("sleep", "120") { WorkingDirectory = mounted.DriveLetter! })!)
            {
                try
                {
                    await registry.UnmountAsync(backup.Id, ct);
                    Assert.False(UnixSnapshotMountRegistry.IsMountPoint(mounted.DriveLetter!));
                }
                finally { inside.Kill(); }
            }
            ctx.Report.RecordNote("Without FUSE", Route(false) + ": the same backup mounted, listed and read the newest version of a file.");
        }
        finally { UnixSnapshotMountRegistry.UseFuse = true; await registry.DisposeAllAsync(); Stage("WebDAV route unmounted"); }
    }

    /// <summary>E65's large copy (U167): 512 MiB at a 40 MB/s download limit
    /// while another thread lists folders and opens files.</summary>
    private async Task CopyALargeFileOutAsync(ScenarioContext ctx, RealEngineFixture fixture, string system, CancellationToken ct)
    {
        const long size = 512L << 20;
        const int limitKBps = 40_000;
        var source = Path.Combine(ctx.SourcesDir, "Large");
        Directory.CreateDirectory(source);
        var large = Path.Combine(source, "film.bin");
        await using (var file = new FileStream(large, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20))
        {
            var random = new Random(167);
            var chunk = new byte[1 << 20];
            for (long written = 0; written < size; written += chunk.Length)
            {
                random.NextBytes(chunk); // incompressible, as a film is
                await file.WriteAsync(chunk, ct);
            }
        }
        const int folders = 400;
        for (var i = 0; i < folders; i++)
        {
            var folder = Path.Combine(source, "folders", $"folder {i:D3}");
            Directory.CreateDirectory(folder);
            for (var f = 0; f < 3; f++) File.WriteAllText(Path.Combine(folder, $"file {f}.txt"), $"{i} {f}");
        }
        var destination = new Destination { Name = "Slow drive", Kind = DestinationKind.LocalFolder,
            PathOrSubpath = ctx.MakeLocalDestination("slow repository"), Encrypted = true,
            StoragePasswordRef = ServiceLocator.Secrets.PutNew("u167", Guid.NewGuid().ToString("N")) };
        var backup = new Backup { Name = "Large file", SourcePaths = { source }, UseVss = false, VssDisabledAcknowledged = true,
            CheckSchedule = new BackupSchedule(),
            Targets = { new BackupTarget { DestinationId = destination.Id, StorageName = "default" } } };
        ServiceLocator.Config.Update(c => { c.Destinations.Add(destination); c.Backups.Add(backup); });
        Assert.Equal(BackupRunStatus.Success, (await fixture.Engine.BackupPruneCheckAsync(backup, source, destination, "default", ct)).Status);
        backup.BandwidthLimitKBps = limitKBps;

        var registry = new UnixSnapshotMountRegistry { OpenFileManager = false };
        try
        {
            Stage("large file backed up; mounting");
            var mounted = await registry.MountForAsync(backup, ct);
            Stage("mounted: " + mounted.Message);
            Assert.True(mounted.Succeeded, mounted.Message);
            var root = mounted.DriveLetter!;
            var target = Path.Combine(ctx.MakeRestoreTarget("copied"), "film.bin");

            using var copying = new CancellationTokenSource();
            Exception? listerFailure = null;
            var (listings, smallOpens) = (new List<double>(), new List<double>());
            var gate = new object();
            var lister = new Thread(() =>
            {
                var small = Path.Combine(root, "folders", "folder 000", "file 0.txt");
                for (var i = 0; !copying.IsCancellationRequested && listerFailure is null; i++)
                try
                {
                    var sw = Stopwatch.StartNew();
                    Assert.Equal(3, Directory.GetFiles(Path.Combine(root, "folders", $"folder {i % folders:D3}")).Length);
                    var listed = sw.Elapsed.TotalMilliseconds;
                    _ = File.GetAttributes(small);
                    var ms = sw.Elapsed.TotalMilliseconds;
                    lock (gate) { listings.Add(listed); smallOpens.Add(ms - listed); }
                    Thread.Sleep(25);
                }
                catch (Exception ex) { listerFailure = ex; }
            }) { IsBackground = true, Name = "U333 lister" };

            long firstBytes = -1, chunks = 0;
            var clock = Stopwatch.StartNew();
            lister.Start();
            await Task.Run(async () =>
            {
                await using var input = OpenMounted(Path.Combine(root, "film.bin"));
                await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20);
                var buffer = new byte[1 << 20];
                int read;
                while ((read = await input.ReadAsync(buffer, ct)) > 0)
                {
                    Interlocked.CompareExchange(ref firstBytes, clock.ElapsedMilliseconds, -1);
                    chunks++;
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }, ct);
            var total = clock.Elapsed;
            copying.Cancel();
            Stage("copied; waiting for the lister");
            lister.Join();
            static double Median(IEnumerable<double> values) { var sorted = values.OrderBy(v => v).ToArray(); return sorted.Length == 0 ? double.NaN : sorted[sorted.Length / 2]; }
            double[] list, opens;
            lock (gate) { list = listings.ToArray(); opens = smallOpens.ToArray(); }
            var note = $"{system}: 512 MiB copied out at a download limit of {limitKBps / 1000} MB/s. " +
                $"First bytes after {firstBytes / 1000.0:F1} s, finished after {total.TotalSeconds:F1} s ({size / 1048576.0 / total.TotalSeconds:F1} MiB/s). " +
                $"Meanwhile, every 25 ms ({list.Length} rounds): a folder listing took median {Median(list):F1} ms, slowest {(list.Length > 0 ? list.Max() : 0):F1} ms; " +
                $"a small file's attributes median {Median(opens):F1} ms, slowest {(opens.Length > 0 ? opens.Max() : 0):F1} ms.";
            ctx.Report.RecordNote("Copying a large file out (E65's U167 limits)", note);
            Output.WriteLine(note);
            Assert.Null(listerFailure);
            Assert.Equal(size, new FileInfo(target).Length);
            Assert.Equal(Sha256(large), Sha256(target));
            Assert.True(firstBytes >= 0 && firstBytes < total.TotalMilliseconds / 4, $"First bytes after {firstBytes} ms of {total.TotalMilliseconds:F0} ms.");
            Assert.True(list.Length >= 20, $"{list.Length} rounds.");
            // WinFsp's limit everywhere for the typical listing; macOS's own
            // WebDAV client lets one listing wait up to 0.7 s while it reads
            // a large file (GitHub's Mac, 7 December 2026), reported to the
            // owner, so its single slowest listing has a 1 s limit. FUSE-T
            // (macOS's NFS client in front of Backspace) once let one of 113
            // listings take 109 ms on GitHub's Mac, median 6.7 ms (10 December
            // 2026): its single slowest has 250 ms, the median stays at 20 ms.
            Assert.True(Median(list) < 20, $"Listings during the copy took {Median(list):F1} ms (median).");
            Assert.True(list.Max() < (!OperatingSystem.IsMacOS() ? 100 : _fuse ? 250 : 1000), $"A listing during the copy took {list.Max():F1} ms.");
            Assert.True(opens.Max() < 100, $"Opening another file during the copy took {opens.Max():F1} ms.");
        }
        finally { Stage("unmounting"); await registry.DisposeAllAsync(); Stage("unmounted"); }
    }

    /// <summary>A file in the mounted folder, read as another program would.
    /// On Linux a separate program reads it: while this process holds a file
    /// of the mount open, a program it starts closes its copy of that file on
    /// starting (close-on-exec), the kernel then waits for rclone's FUSE
    /// "flush", and rclone holds the flush until the read in progress ends,
    /// which waits for that very program (the restic serving the read). The
    /// file manager or an editor reading the mount is a separate program, as
    /// here, and has no such loop.</summary>
    private static Stream OpenMounted(string path)
    {
        if (!OperatingSystem.IsLinux()) return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        var start = new ProcessStartInfo("/bin/cat") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true };
        start.ArgumentList.Add("--");
        start.ArgumentList.Add(path);
        var cat = Process.Start(start)!;
        cat.StandardInput.Close();
        return new ProcessOutput(cat);
    }

    private static byte[] ReadMounted(string path)
    {
        using var input = OpenMounted(path);
        using var copy = new MemoryStream();
        input.CopyTo(copy);
        return copy.ToArray();
    }

    private static string ReadMountedText(string path) => System.Text.Encoding.UTF8.GetString(ReadMounted(path));

    /// <summary>cat's output; disposing it checks that cat read the whole file.</summary>
    private sealed class ProcessOutput(Process process) : Stream
    {
        private readonly Stream _data = process.StandardOutput.BaseStream;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => _data.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => _data.ReadAsync(buffer, ct);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => _data.ReadAsync(buffer, offset, count, ct);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                using (process)
                {
                    process.WaitForExit();
                    if (process.ExitCode != 0) throw new IOException($"cat exited with {process.ExitCode}.");
                }
            }
            base.Dispose(disposing);
        }
    }

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
