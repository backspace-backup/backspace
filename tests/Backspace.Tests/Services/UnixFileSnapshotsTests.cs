using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Services.Platform.Unix;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U338 (owner, 7 December 2026: "Go for both"): snapshots of open
/// files on Linux (btrfs, LVM) and macOS (APFS). On GitHub's runners
/// (passwordless sudo) the root helper really runs, on disk images made for
/// the test on Linux and on the runner's own disk on macOS; a file changed
/// after the snapshot is taken is backed up as it was.</summary>
[Collection("UnixFileSnapshots")]
public sealed class UnixFileSnapshotsTests
{
    [Fact]
    public void Mountinfo_is_read_with_its_escapes_and_the_deepest_last_mount_wins()
    {
        var text =
            "22 1 0:21 / / rw,relatime shared:1 - ext4 /dev/sda1 rw\n" +
            "30 22 0:31 /@home /home rw,relatime shared:2 - btrfs /dev/sda2 rw,subvol=/@home\n" +
            "31 30 0:32 / /home/bob/My\\040Disk rw - xfs /dev/mapper/vg-data rw\n" +
            "32 22 0:33 / /home rw - tmpfs tmpfs rw\n";
        var mounts = UnixFileSnapshots.LinuxMount.Parse(text);
        Assert.Equal(4, mounts.Count);
        Assert.Equal("/home/bob/My Disk", mounts[2].MountPoint);
        Assert.Equal("/@home", mounts[1].Root);
        Assert.Equal(("btrfs", "/dev/sda2"), (mounts[1].Type, mounts[1].Source));
        // Mounted later over /home: tmpfs hides the btrfs one.
        Assert.Equal("tmpfs", UnixFileSnapshots.LinuxMount.Containing(mounts, "/home/bob")!.Type);
        Assert.Equal("xfs", UnixFileSnapshots.LinuxMount.Containing(mounts, "/home/bob/My Disk/x")!.Type);
        Assert.Equal("ext4", UnixFileSnapshots.LinuxMount.Containing(mounts, "/homework")!.Type);
    }

    [Fact]
    public void Mac_volumes_include_the_firmlinked_folders_of_the_data_volume()
    {
        var mounts = UnixFileSnapshots.MacMount.Parse(
            "/dev/disk3s1s1 on / (apfs, sealed, local, read-only, journaled)\n" +
            "/dev/disk3s5 on /System/Volumes/Data (apfs, local, journaled, nobrowse, protect)\n" +
            "/dev/disk5s1 on /Volumes/My Passport (exfat, local, nodev, nosuid)\n");
        Assert.Equal(3, mounts.Count);
        Assert.Equal(("/dev/disk5s1", "/Volumes/My Passport", "exfat"), (mounts[2].Device, mounts[2].MountPoint, mounts[2].Type));
        const string firmlinks = "/AppleInternal\tAppleInternal\n/Applications\tApplications\n/Users\tUsers\n/private/var\tprivate/var\n";
        Assert.True(UnixFileSnapshots.MacMount.FirmLinked("/Users/bob/Documents", firmlinks));
        Assert.False(UnixFileSnapshots.MacMount.FirmLinked("/usr/bin", firmlinks));
        Assert.False(UnixFileSnapshots.MacMount.FirmLinked("/Userspace", firmlinks));
        if (OperatingSystem.IsMacOS())
            Assert.Equal("/dev/disk3s5", UnixFileSnapshots.MacMount.Containing(mounts, "/Users/bob")!.Device);
        Assert.Equal("exfat", UnixFileSnapshots.MacMount.Containing(mounts, "/Volumes/My Passport/x")!.Type);
    }

    [Fact]
    public void Paths_are_joined_and_written_for_restic()
    {
        Assert.Equal("", UnixFileSnapshots.Below("/home/bob", "/home/bob"));
        Assert.Equal("/bob", UnixFileSnapshots.Below("/home/bob", "/home"));
        Assert.Equal("/home/bob", UnixFileSnapshots.Below("/home/bob", "/"));
        Assert.Equal("/snap/bob", UnixFileSnapshots.Join("/snap", "/bob"));
        Assert.Equal("/x", UnixFileSnapshots.Join("/", "/x"));
        Assert.Equal("/snap", UnixFileSnapshots.Join("/snap", ""));
        Assert.True(UnixFileSnapshots.Under("/home/bob", "/home"));
        Assert.False(UnixFileSnapshots.Under("/homework", "/home"));
        Assert.Equal(@"/a\=b\\c", UnixFileSnapshots.Escape(@"/a=b\c"));
        Assert.Equal(new[] { "home/bob/sub", "var/lib/x" }, UnixFileSnapshots.Helper.BtrfsListPaths(
            "ID 260 gen 21 top level 256 path home/bob/sub\nID 261 gen 22 top level 5 path <FS_TREE>/var/lib/x\n\n"));
        var session = new UnixFileSnapshots.Session(null, [("/home/bob", "/run/b/mnt/top/s1/bob"), ("/home/bob/usb", "/home/bob/usb")], [], [], "/run/b/mnt");
        Assert.Equal(new[] { "--snapshot-map", "/home/bob=/run/b/mnt/top/s1/bob", "--snapshot-map", "/home/bob/usb=/home/bob/usb", "--exclude", "/run/b/mnt", "--exclude", ".backspace-snapshots" }, session.Flags);
        Assert.True(session.Snapshotted);
        Assert.False(new UnixFileSnapshots.Session(null, [("/a", "/a")], [], [], "/m").Snapshotted);
        Assert.Empty(new UnixFileSnapshots.Session(null, [], ["no snapshot"], [], "/m").Flags);
    }

    [Fact]
    public void The_helper_is_set_up_with_the_service_as_root_for_this_copy()
    {
        const string exe = "/opt/Bob's 100% $Apps/Backspace";
        var unit = UnixBackgroundService.HelperUnit(exe, "bob");
        Assert.DoesNotContain("User=", unit);
        Assert.Contains("ExecStart=/bin/sh -c \"exec \\\"$$1\\\" --snapshot-helper \\\"$$2\\\" \\\"$$1\\\"\" backspace \"/opt/Bob's 100%% $$Apps/Backspace\" \"bob\"", unit);
        var plist = UnixBackgroundService.HelperPlist(exe, "bob");
        Assert.DoesNotContain("UserName", plist);
        Assert.Contains("<string>--snapshot-helper</string>\n\t\t<string>bob</string>", plist);
        foreach (var mac in new[] { false, true })
        {
            var script = UnixBackgroundService.InstallScript(exe, "bob", "/home/bob", mac);
            var written = script.Split('\'').Where((_, i) => i % 2 == 1)
                .Select(p => { try { return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(p)); } catch (FormatException) { return null; } })
                .Where(p => p is not null).ToList();
            Assert.Contains(mac ? UnixBackgroundService.HelperPlist(exe, "bob") : UnixBackgroundService.HelperUnit(exe, "bob"), written);
            Assert.Contains(UnixBackgroundService.HelperName(exe, mac), UnixBackgroundService.RemoveScript(exe, mac));
        }
        Assert.StartsWith("/run/backspace-", UnixFileSnapshots.RunDirectory(exe).Replace("/private/var/run/", "/run/"));
    }

    // ───────────── the real thing, on GitHub's runners ─────────────

    private static bool CanSudo => !OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("CI") == "true"
        && UnixBackgroundService.Run("sudo", "-n", "true").Code == 0;

    /// <summary>macOS: why this Mac can't make a Time Machine snapshot, or
    /// null. GitHub's macOS machines answer tmutil "RPC version wrong", as root
    /// too: there the APFS tests can't run, and say so.</summary>
    private static readonly Lazy<string?> MacNoSnapshots = new(() =>
    {
        var made = Sudo("tmutil localsnapshot");
        var date = System.Text.RegularExpressions.Regex.Match(made.Output, @"\d{4}-\d{2}-\d{2}-\d{6}");
        if (made.Code == 0 && date.Success) { Sudo("tmutil deletelocalsnapshots " + date.Value); return null; }
        return "This Mac can't make Time Machine snapshots: tmutil localsnapshot answered " + made.Output.Trim().ReplaceLineEndings(" ");
    });

    private static (int Code, string Output) Sudo(string script)
        => UnixBackgroundService.Run("sudo", ["-n", "/bin/sh", "-c", script], TimeSpan.FromMinutes(3));

    private static string Q(string s) => "'" + s.Replace("'", "'\\''") + "'";

    /// <summary>The helper as root, serving a stand-in program path (its own
    /// folder under /run), until disposed.</summary>
    private sealed class RootHelper : IDisposable
    {
        private readonly Process _process;
        public readonly string Program;
        public RootHelper(string folder)
        {
            Program = Path.Combine(folder, "Backspace");
            var root = Environment.GetEnvironmentVariable("DOTNET_ROOT");
            var dotnet = !string.IsNullOrEmpty(root) && File.Exists(Path.Combine(root, "dotnet")) ? Path.Combine(root, "dotnet")
                : (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':').Select(d => Path.Combine(d, "dotnet")).First(File.Exists);
            dotnet = new FileInfo(dotnet).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? dotnet;
            var start = new ProcessStartInfo("sudo") { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var a in new[] { "-n", "env", "DOTNET_ROOT=" + Path.GetDirectoryName(dotnet), dotnet, typeof(UnixFileSnapshots).Assembly.Location,
                         UnixFileSnapshots.HelperArgument, Environment.UserName, Program })
                start.ArgumentList.Add(a);
            _process = Process.Start(start)!;
            var socket = UnixFileSnapshots.SocketPath(Program);
            var until = DateTime.UtcNow.AddSeconds(60);
            while (!File.Exists(socket) && !_process.HasExited && DateTime.UtcNow < until) Thread.Sleep(200);
            Assert.True(File.Exists(socket), "The helper didn't start: " + (_process.HasExited ? _process.StandardError.ReadToEnd() : "no socket"));
        }

        /// <summary>It ended by itself, within a minute.</summary>
        public bool Ended() => _process.WaitForExit(60_000);

        public void Dispose()
        {
            Sudo("pkill -TERM -f -- " + Q(UnixFileSnapshots.HelperArgument + " " + Environment.UserName + " " + Program));
            if (!_process.WaitForExit(30_000)) Sudo("pkill -KILL -f -- " + Q(Program));
            _process.Dispose();
        }
    }

    /// <summary>U438: another account can't enter the folder the snapshots are
    /// mounted in, and a program marked to run as root doesn't from there.</summary>
    private static void AssertOnlyTheOwnerReads(string program, string target)
    {
        var folder = UnixFileSnapshots.MountRoot(program);
        Assert.Equal(UnixFileMode.None, File.GetUnixFileMode(folder) & (UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute));
        var nobody = Sudo($"sudo -n -u nobody ls {Q(target)}");
        Assert.True(nobody.Code != 0, "Another account listed the snapshot: " + nobody.Output);
        var mount = File.ReadLines("/proc/self/mountinfo")
            .Last(l => UnixFileSnapshots.LinuxMount.Parse(l) is [{ } m] && m.MountPoint != "/" && UnixFileSnapshots.Under(target, m.MountPoint));
        Assert.Contains("nosuid", mount.Split(' ')[5]);
        Assert.Contains("nodev", mount.Split(' ')[5]);
    }

    /// <summary>Linux: a btrfs disk image mounted at <paramref name="at"/>, owned by this account.</summary>
    private static Action MountBtrfs(string image, string at)
    {
        Directory.CreateDirectory(at);
        var made = Sudo($"set -e; truncate -s 300M {Q(image)}; mkfs.btrfs -q {Q(image)}; mount -o loop {Q(image)} {Q(at)}; chown {Environment.UserName} {Q(at)}");
        Assert.True(made.Code == 0, "btrfs image: " + made.Output);
        return () => Sudo($"umount {Q(at)}; rm -f {Q(image)}");
    }

    /// <summary>U463: the root helper went on with the version it was started
    /// with after Backspace was updated, until the computer restarted. It
    /// ends once nothing is read through it, and the system starts it again.</summary>
    [Fact]
    public async Task The_helper_ends_when_the_program_was_updated_and_not_before()
    {
        if (!OperatingSystem.IsLinux() || !CanSudo) Assert.Skip("Linux runners with passwordless sudo only.");
        using var ws = new TempWorkspace("u463-helper");
        var app = Path.Combine(ws.Root, "app");
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, "Backspace"), "as installed");
        using var helper = new RootHelper(app);
        await Task.Delay(TimeSpan.FromSeconds(35), TestContext.Current.CancellationToken);
        Assert.True(File.Exists(UnixFileSnapshots.SocketPath(helper.Program))); // the same program: it stays
        File.SetLastWriteTimeUtc(helper.Program, DateTime.UtcNow.AddMinutes(1));
        Assert.True(helper.Ended());
    }

    [Fact]
    public async Task Linux_btrfs_a_file_changed_after_the_snapshot_is_read_as_it_was_and_the_snapshot_goes()
    {
        if (!OperatingSystem.IsLinux() || !CanSudo) Assert.Skip("Linux runners with passwordless sudo only.");
        using var ws = new TempWorkspace("u338-btrfs");
        var source = Path.Combine(ws.Root, "data");
        var unmount = MountBtrfs(Path.Combine(ws.Root, "disk.img"), source);
        try
        {
            File.WriteAllText(Path.Combine(source, "notes.txt"), "before");
            // A subvolume inside the source: an empty folder in the snapshot, so snapshotted too.
            Assert.Equal(0, Sudo($"btrfs subvolume create {Q(Path.Combine(source, "inner"))} && chown {Environment.UserName} {Q(Path.Combine(source, "inner"))}").Code);
            File.WriteAllText(Path.Combine(source, "inner", "deep.txt"), "inner before");
            using var helper = new RootHelper(Path.Combine(ws.Root, "app"));
            Assert.True(UnixFileSnapshots.Possible(source));
            string target, innerTarget;
            using (var session = await UnixFileSnapshots.OpenAsync(helper.Program, source, TestContext.Current.CancellationToken))
            {
                Assert.Empty(session.Errors);
                Assert.True(session.Snapshotted);
                target = session.Maps.Single(m => m.Source == source).Target;
                innerTarget = session.Maps.Single(m => m.Source == Path.Combine(source, "inner")).Target;
                File.WriteAllText(Path.Combine(source, "notes.txt"), "after");
                File.WriteAllText(Path.Combine(source, "inner", "deep.txt"), "inner after");
                Assert.Equal("before", File.ReadAllText(Path.Combine(target, "notes.txt")));
                Assert.Equal("inner before", File.ReadAllText(Path.Combine(innerTarget, "deep.txt")));
                AssertOnlyTheOwnerReads(helper.Program, target);
                Assert.ThrowsAny<IOException>(() => File.WriteAllText(Path.Combine(target, "notes.txt"), "x"));
            }
            // Closing the connection removes the snapshots and their mount.
            var until = DateTime.UtcNow.AddSeconds(30);
            while (Directory.Exists(target) && DateTime.UtcNow < until) await Task.Delay(200, TestContext.Current.CancellationToken);
            Assert.False(Directory.Exists(target));
            var left = Sudo($"btrfs subvolume list {Q(source)}");
            Assert.DoesNotContain(".backspace-snapshots/bs", left.Output);
        }
        finally { unmount(); }
    }

    /// <summary>U463: a disk inside the source that can't be snapshotted
    /// (mounted read-only) was an empty folder in the backup, and so was every
    /// disk after it; and so were subvolumes past the first 100. They are read
    /// as they are, and the disk's failure is said.</summary>
    [Fact]
    public async Task Linux_what_cannot_be_snapshotted_inside_a_source_is_read_as_it_is()
    {
        if (!OperatingSystem.IsLinux() || !CanSudo) Assert.Skip("Linux runners with passwordless sudo only.");
        using var ws = new TempWorkspace("u463-inner");
        var source = Path.Combine(ws.Root, "data");
        var unmount = MountBtrfs(Path.Combine(ws.Root, "disk.img"), source);
        // Before it in the list of mounts, by name's length, and after it.
        var (readOnly, after) = (Path.Combine(source, "ro"), Path.Combine(source, "after"));
        Action? unmountReadOnly = null, unmountAfter = null;
        try
        {
            unmountReadOnly = MountBtrfs(Path.Combine(ws.Root, "ro.img"), readOnly);
            File.WriteAllText(Path.Combine(readOnly, "old.txt"), "old");
            var image = Path.Combine(ws.Root, "ro.img");
            // The device itself, not just this mount: Linux mounts the rest of
            // a btrfs disk writable beside a read-only mount of it.
            var again = Sudo($"set -e; umount {Q(readOnly)}; mount -o ro $(losetup -r -f --show {Q(image)}) {Q(readOnly)}");
            Assert.True(again.Code == 0, again.Output);
            var device = UnixFileSnapshots.LinuxMount.Read().Single(m => m.MountPoint == readOnly).Source;
            unmountReadOnly = () => Sudo($"umount {Q(readOnly)}; losetup -d {device}; rm -f {Q(image)}");
            unmountAfter = MountBtrfs(Path.Combine(ws.Root, "after.img"), after);
            File.WriteAllText(Path.Combine(after, "late.txt"), "late");
            const int many = UnixFileSnapshots.Helper.MostNested + 5;
            var made = Sudo($"cd {Q(source)}; for i in $(seq 1 {many}); do btrfs subvolume create sub$i > /dev/null && echo $i > sub$i/f.txt || exit 1; done");
            Assert.True(made.Code == 0, made.Output);
            using var helper = new RootHelper(Path.Combine(ws.Root, "app"));
            using var session = await UnixFileSnapshots.OpenAsync(helper.Program, source, TestContext.Current.CancellationToken);
            string Target(string path) => session.Maps.Single(m => m.Source == path).Target;
            Assert.Contains(readOnly, Assert.Single(session.Errors));
            Assert.Equal(readOnly, Target(readOnly));
            Assert.Equal("old", File.ReadAllText(Path.Combine(Target(readOnly), "old.txt")));
            Assert.NotEqual(after, Target(after));
            Assert.Equal("late", File.ReadAllText(Path.Combine(Target(after), "late.txt")));
            Assert.NotEqual(source, Target(source));
            var live = 0;
            for (var i = 1; i <= many; i++)
            {
                var sub = Path.Combine(source, "sub" + i);
                Assert.Equal(i.ToString(System.Globalization.CultureInfo.InvariantCulture), File.ReadAllText(Path.Combine(Target(sub), "f.txt")).Trim());
                if (Target(sub) == sub) live++;
            }
            Assert.Equal(5, live);
            Assert.Single(session.Notes, n => n.Contains("subvolumes", StringComparison.Ordinal));
        }
        finally { unmountAfter?.Invoke(); unmountReadOnly?.Invoke(); unmount(); }
    }

    /// <summary>U382: two backups of one filesystem starting together read one
    /// snapshot, dated when it was made, which goes when the last lets it go.</summary>
    [Fact]
    public async Task Linux_btrfs_backups_starting_together_share_one_snapshot_until_the_last_lets_it_go()
    {
        if (!OperatingSystem.IsLinux() || !CanSudo) Assert.Skip("Linux runners with passwordless sudo only.");
        using var ws = new TempWorkspace("u382-btrfs");
        var disk = Path.Combine(ws.Root, "data");
        var unmount = MountBtrfs(Path.Combine(ws.Root, "disk.img"), disk);
        try
        {
            var photos = Directory.CreateDirectory(Path.Combine(disk, "photos")).FullName;
            var documents = Directory.CreateDirectory(Path.Combine(disk, "documents")).FullName;
            File.WriteAllText(Path.Combine(photos, "a.txt"), "photo before");
            File.WriteAllText(Path.Combine(documents, "b.txt"), "document before");
            using var helper = new RootHelper(Path.Combine(ws.Root, "app"));
            var ct = TestContext.Current.CancellationToken;
            var first = await UnixFileSnapshots.OpenAsync(helper.Program, photos, ct);
            File.WriteAllText(Path.Combine(documents, "b.txt"), "document after");
            var second = await UnixFileSnapshots.OpenAsync(helper.Program, documents, ct);
            Assert.Empty(first.Errors);
            Assert.Empty(second.Errors);
            Assert.False(first.Shared);
            Assert.True(second.Shared);
            var photosTarget = first.Maps.Single(m => m.Source == photos).Target;
            var documentsTarget = second.Maps.Single(m => m.Source == documents).Target;
            // One snapshot: the same folder above both.
            Assert.Equal(Path.GetDirectoryName(photosTarget), Path.GetDirectoryName(documentsTarget));
            // Read as it was when the first backup's snapshot was made.
            Assert.Equal("document before", File.ReadAllText(Path.Combine(documentsTarget, "b.txt")));
            var time = second.Flags.ToList();
            Assert.Equal(second.MadeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture), time[time.IndexOf("--time") + 1]);
            Assert.DoesNotContain("--time", first.Flags);
            first.Dispose();
            await Task.Delay(1000, ct);
            Assert.Equal("photo before", File.ReadAllText(Path.Combine(photosTarget, "a.txt")));
            second.Dispose();
            var until = DateTime.UtcNow.AddSeconds(30);
            while (Directory.Exists(photosTarget) && DateTime.UtcNow < until) await Task.Delay(200, ct);
            Assert.False(Directory.Exists(photosTarget));
            Assert.DoesNotContain(".backspace-snapshots/bs", Sudo($"btrfs subvolume list {Q(disk)}").Output);
        }
        finally { unmount(); }
    }

    /// <summary>U463: as Fedora sets it up, / and /home are two subvolumes of
    /// one filesystem, each mounted. A backup of everything ends before one of
    /// /home that shares its snapshot: the other keeps reading, and nothing is
    /// left when it ends.</summary>
    [Fact]
    public async Task Linux_btrfs_a_shared_snapshot_stays_readable_when_the_backup_that_made_it_ends_first()
    {
        if (!OperatingSystem.IsLinux() || !CanSudo) Assert.Skip("Linux runners with passwordless sudo only.");
        using var ws = new TempWorkspace("u463-btrfs");
        var disk = Path.Combine(ws.Root, "data");
        var home = Path.Combine(disk, "home");
        var unmount = MountBtrfs(Path.Combine(ws.Root, "disk.img"), disk);
        try
        {
            var made = Sudo($"set -e; btrfs subvolume create {Q(Path.Combine(disk, "@home"))}; mkdir {Q(home)}; mount -o subvol=@home $(findmnt -no SOURCE {Q(disk)} | sed 's/\\[.*//') {Q(home)}; mkdir {Q(Path.Combine(home, "documents"))}; chown -R {Environment.UserName} {Q(home)}");
            Assert.True(made.Code == 0, "second subvolume: " + made.Output);
            var documents = Path.Combine(home, "documents");
            File.WriteAllText(Path.Combine(documents, "b.txt"), "document before");
            using var helper = new RootHelper(Path.Combine(ws.Root, "app"));
            var ct = TestContext.Current.CancellationToken;
            var whole = await UnixFileSnapshots.OpenAsync(helper.Program, disk, ct);
            Assert.Empty(whole.Errors);
            var own = await UnixFileSnapshots.OpenAsync(helper.Program, documents, ct);
            Assert.Empty(own.Errors);
            Assert.True(own.Shared);
            var target = own.Maps.Single(m => m.Source == documents).Target;
            whole.Dispose();
            await Task.Delay(2000, ct);
            Assert.Equal("document before", File.ReadAllText(Path.Combine(target, "b.txt")));
            own.Dispose();
            var until = DateTime.UtcNow.AddSeconds(30);
            while (Sudo($"btrfs subvolume list {Q(disk)}").Output.Contains(".backspace-snapshots/bs", StringComparison.Ordinal) && DateTime.UtcNow < until) await Task.Delay(200, ct);
            Assert.DoesNotContain(".backspace-snapshots/bs", Sudo($"btrfs subvolume list {Q(disk)}").Output);
            Assert.False(Directory.Exists(target));
        }
        finally { Sudo($"umount {Q(home)}"); unmount(); }
    }

    [Fact]
    public async Task Linux_lvm_a_file_changed_after_the_snapshot_is_read_as_it_was_and_the_snapshot_goes()
    {
        if (!OperatingSystem.IsLinux() || !CanSudo) Assert.Skip("Linux runners with passwordless sudo only.");
        using var ws = new TempWorkspace("u338-lvm");
        var source = Path.Combine(ws.Root, "data");
        Directory.CreateDirectory(source);
        var image = Path.Combine(ws.Root, "pv.img");
        var vg = "bstest" + Guid.NewGuid().ToString("N")[..6];
        var made = Sudo($"set -e; truncate -s 400M {Q(image)}; loop=$(losetup -f --show {Q(image)}); echo $loop > {Q(image + ".loop")}; " +
                        $"pvcreate -q $loop; vgcreate -q {vg} $loop; lvcreate -q -L 200M -n data {vg}; mkfs.ext4 -q /dev/{vg}/data; " +
                        $"mount /dev/{vg}/data {Q(source)}; chown {Environment.UserName} {Q(source)}");
        try
        {
            Assert.True(made.Code == 0, "LVM image: " + made.Output);
            File.WriteAllText(Path.Combine(source, "notes.txt"), "before");
            using var helper = new RootHelper(Path.Combine(ws.Root, "app"));
            Assert.True(UnixFileSnapshots.Possible(source));
            string target;
            using (var session = await UnixFileSnapshots.OpenAsync(helper.Program, source, TestContext.Current.CancellationToken))
            {
                Assert.Empty(session.Errors);
                Assert.True(session.Snapshotted, string.Join(" | ", session.Notes));
                target = session.Maps.Single(m => m.Source == source).Target;
                File.WriteAllText(Path.Combine(source, "notes.txt"), "after");
                Assert.Equal("before", File.ReadAllText(Path.Combine(target, "notes.txt")));
                Assert.Contains(UnixBackgroundService.Run("sudo", "-n", "lvs", "--noheadings", "-o", "lv_name", vg).Output.Split('\n'), l => l.Trim().StartsWith("bs", StringComparison.Ordinal));
            }
            var until = DateTime.UtcNow.AddSeconds(30);
            while (UnixBackgroundService.Run("sudo", "-n", "lvs", "--noheadings", "-o", "lv_name", vg).Output.Contains("bs", StringComparison.Ordinal) && DateTime.UtcNow < until)
                await Task.Delay(200, TestContext.Current.CancellationToken);
            Assert.DoesNotContain("bs", UnixBackgroundService.Run("sudo", "-n", "lvs", "--noheadings", "-o", "lv_name", vg).Output);
            Assert.False(Directory.Exists(target));
        }
        finally
        {
            Sudo($"umount {Q(source)}; vgremove -q -f {vg}; loop=$(cat {Q(image + ".loop")}); pvremove -q $loop; losetup -d $loop; rm -f {Q(image)} {Q(image + ".loop")}");
        }
    }

    /// <summary>U463: more changes than an LVM snapshot has room for: every
    /// file then answers "input/output error". The helper says why.</summary>
    [Fact]
    public async Task Linux_an_lvm_snapshot_that_runs_out_of_room_says_so_and_goes()
    {
        if (!OperatingSystem.IsLinux() || !CanSudo) Assert.Skip("Linux runners with passwordless sudo only.");
        using var ws = new TempWorkspace("u463-lvm");
        var source = Path.Combine(ws.Root, "data");
        Directory.CreateDirectory(source);
        var image = Path.Combine(ws.Root, "pv.img");
        var vg = "bsfull" + Guid.NewGuid().ToString("N")[..6];
        var made = Sudo($"set -e; truncate -s 400M {Q(image)}; loop=$(losetup -f --show {Q(image)}); echo $loop > {Q(image + ".loop")}; " +
                        $"pvcreate -q $loop; vgcreate -q {vg} $loop; lvcreate -q -L 330M -n data {vg}; mkfs.ext4 -q /dev/{vg}/data; " +
                        $"mount /dev/{vg}/data {Q(source)}; chown {Environment.UserName} {Q(source)}");
        try
        {
            Assert.True(made.Code == 0, "LVM image: " + made.Output);
            using var helper = new RootHelper(Path.Combine(ws.Root, "app"));
            using (var session = await UnixFileSnapshots.OpenAsync(helper.Program, source, TestContext.Current.CancellationToken))
            {
                Assert.Empty(session.Errors);
                Assert.True(session.Snapshotted, string.Join(" | ", session.Notes));
                Assert.Null(await session.FailureAsync());
                var data = new byte[1 << 20];
                await using (var big = File.Create(Path.Combine(source, "big.bin")))
                    for (var i = 0; i < 120; i++) { Random.Shared.NextBytes(data); big.Write(data); }
                Sudo("sync");
                var why = await session.FailureAsync();
                Assert.Contains("ran out of room", why);
                Assert.Contains(source, why);
            }
            var until = DateTime.UtcNow.AddSeconds(30);
            string Left() => UnixBackgroundService.Run("sudo", "-n", "lvs", "--noheadings", "-o", "lv_name", vg).Output;
            while (Left().Split('\n').Any(l => l.Trim().StartsWith("bs", StringComparison.Ordinal)) && DateTime.UtcNow < until) await Task.Delay(200, TestContext.Current.CancellationToken);
            Assert.DoesNotContain(Left().Split('\n'), l => l.Trim().StartsWith("bs", StringComparison.Ordinal));
        }
        finally
        {
            Sudo($"umount {Q(source)}; vgremove -q -f {vg}; loop=$(cat {Q(image + ".loop")}); pvremove -q $loop; losetup -d $loop; rm -f {Q(image)} {Q(image + ".loop")}");
        }
    }

    /// <summary>U338 (owner, 9 December 2026: "OK build this"): ext4 on a plain
    /// partition, Ubuntu's default, through blksnap, installed by Backspace's
    /// own installer on GitHub's Ubuntu. A file changed after the snapshot is
    /// read as it was; the storage file stays out of the backup and goes with
    /// the snapshot; a helper killed while a snapshot is open removes it when
    /// it starts again.</summary>
    [Fact]
    public async Task Linux_ext4_with_blksnap_a_file_changed_after_the_snapshot_is_read_as_it_was_and_the_snapshot_goes()
    {
        if (!OperatingSystem.IsLinux() || !CanSudo) Assert.Skip("Linux runners with passwordless sudo only.");
        if (!Blksnap.Available())
        {
            BlksnapInstaller.RunAsRoot = script =>
            {
                var (code, output) = UnixBackgroundService.Run("sudo", ["-n", "/bin/sh", "-c", script], TimeSpan.FromMinutes(30));
                return code == 0 ? Task.CompletedTask : throw new IOException($"installer exit {code}: {output}");
            };
            try { Assert.True((await BlksnapInstaller.InstallAsync()).Loaded); }
            finally { BlksnapInstaller.RunAsRoot = null; }
        }
        Assert.True(File.Exists(Blksnap.ControlDevice));
        using var ws = new TempWorkspace("u338-blksnap");
        var source = Path.Combine(ws.Root, "data");
        Directory.CreateDirectory(source);
        var image = Path.Combine(ws.Root, "ext4.img");
        var storage = Path.Combine(source, UnixFileSnapshots.BtrfsFolder);
        string StorageFiles() => Sudo($"ls {Q(storage)} 2>/dev/null | grep -c 'diff$' || true").Output.Trim();
        // 3 GiB, sparse: a snapshot may use half the free space, and needs 1 GiB of it.
        // Inode tables zeroed at once, not by ext4's background thread: its
        // 2 MiB zeroing requests, arriving while the snapshot was taken, are
        // refused by blksnap ("Data zeroing operation cannot be processed"),
        // which then marks the snapshot corrupted (2 of 5 GitHub runs).
        var made = Sudo($"set -e; truncate -s 3G {Q(image)}; loop=$(losetup -f --show {Q(image)}); echo $loop > {Q(image + ".loop")}; " +
                        $"mkfs.ext4 -q -E lazy_itable_init=0,lazy_journal_init=0 $loop; mount $loop {Q(source)}; chown {Environment.UserName} {Q(source)}");
        try
        {
            Assert.True(made.Code == 0, "ext4 image: " + made.Output);
            Assert.True(BlksnapInstaller.NeedsIt(source));
            File.WriteAllText(Path.Combine(source, "notes.txt"), "before");
            var big = new byte[64 * 1024 * 1024];
            new Random(338).NextBytes(big);
            File.WriteAllBytes(Path.Combine(source, "big.bin"), big);
            var expected = System.Security.Cryptography.SHA256.HashData(big);
            Assert.True(UnixFileSnapshots.Possible(source));
            string target;
            using (var helper = new RootHelper(Path.Combine(ws.Root, "app")))
            {
                using (var session = await UnixFileSnapshots.OpenAsync(helper.Program, source, TestContext.Current.CancellationToken))
                {
                    Assert.Empty(session.Errors);
                    Assert.True(session.Snapshotted, string.Join(" | ", session.Notes));
                    target = session.Maps.Single(m => m.Source == source).Target;
                    Assert.Contains(UnixFileSnapshots.BtrfsFolder, session.Flags);
                    // Changed after the snapshot, many chunks of it.
                    File.WriteAllText(Path.Combine(source, "notes.txt"), "after");
                    new Random(1).NextBytes(big);
                    File.WriteAllBytes(Path.Combine(source, "big.bin"), big);
                    Sudo("sync");
                    // On 9 December 2026 one run out of three read EIO here: say
                    // what the kernel and blksnap said when it happens.
                    try
                    {
                        Assert.Equal("before", File.ReadAllText(Path.Combine(target, "notes.txt")));
                        Assert.Equal(expected, System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(target, "big.bin"))));
                    }
                    catch (IOException ex)
                    {
                        var kernel = Sudo("dmesg | grep -iE 'blksnap|vbsnap|ext4|i/o error|loop' | tail -60").Output;
                        throw new IOException($"{ex.Message}\nhelper notes: {string.Join(" | ", session.Notes)}\nstorage: "
                            + Sudo($"ls -ls {Q(storage)} 2>&1; df -h {Q(source)}").Output + "\nkernel:\n" + kernel, ex);
                    }
                    Assert.Equal("1", StorageFiles());
                }
                var until = DateTime.UtcNow.AddSeconds(30);
                // The mount goes first, then the snapshot and its storage.
                while ((Directory.Exists(target) || StorageFiles() != "0" || Directory.GetFiles("/dev", "vbsnap*").Length > 0) && DateTime.UtcNow < until)
                    await Task.Delay(200, TestContext.Current.CancellationToken);
                Assert.False(Directory.Exists(target));
                Assert.Equal("0", StorageFiles());
                Assert.Empty(Directory.GetFiles("/dev", "vbsnap*"));
                Assert.Equal("after", File.ReadAllText(Path.Combine(source, "notes.txt")));

                // Killed with a snapshot open: the next start removes it.
                var leftover = await UnixFileSnapshots.OpenAsync(helper.Program, source, TestContext.Current.CancellationToken);
                Assert.True(leftover.Snapshotted, string.Join(" | ", leftover.Notes.Concat(leftover.Errors)));
                Assert.Single(Directory.GetFiles("/dev", "vbsnap*"));
                Sudo("pkill -KILL -f -- " + Q(UnixFileSnapshots.HelperArgument + " " + Environment.UserName + " " + helper.Program));
                leftover.Dispose();
                await Task.Delay(1000, TestContext.Current.CancellationToken);
                Assert.Single(Directory.GetFiles("/dev", "vbsnap*"));
                Assert.Equal("1", StorageFiles());
                // Its socket stays behind: gone, so the next start is waited for.
                Sudo("rm -f " + Q(UnixFileSnapshots.SocketPath(helper.Program)));
                using var again = new RootHelper(Path.Combine(ws.Root, "app"));
                Assert.Empty(Directory.GetFiles("/dev", "vbsnap*"));
                Assert.Equal("0", StorageFiles());
            }
        }
        finally
        {
            Sudo($"umount -l {Q(source)}; loop=$(cat {Q(image + ".loop")}); losetup -d $loop; rm -f {Q(image)} {Q(image + ".loop")}");
        }
    }

    /// <summary>U338 (owner: "Make sure you're using the SOTA equivalent of
    /// VSS that other backup software are using"): ZFS, as zfs-auto-snapshot
    /// and Sanoid snapshot it. A pool on a disk image, with a dataset nested
    /// inside the source: both are read as they were.</summary>
    [Fact]
    public async Task Linux_zfs_a_file_changed_after_the_snapshot_is_read_as_it_was_and_the_snapshot_goes()
    {
        if (!OperatingSystem.IsLinux() || !CanSudo) Assert.Skip("Linux runners with passwordless sudo only.");
        if (UnixBackgroundService.Run("sudo", "-n", "sh", "-c", "command -v zpool && modprobe zfs").Code != 0) Assert.Skip("ZFS isn't available on this runner.");
        using var ws = new TempWorkspace("u338-zfs");
        var source = Path.Combine(ws.Root, "data");
        Directory.CreateDirectory(source);
        var image = Path.Combine(ws.Root, "pool.img");
        var pool = "bstest" + Guid.NewGuid().ToString("N")[..6];
        var made = Sudo($"set -e; truncate -s 300M {Q(image)}; zpool create -m {Q(source)} {pool} {Q(image)}; zfs create {pool}/inner; " +
                        $"chown {Environment.UserName} {Q(source)} {Q(Path.Combine(source, "inner"))}");
        try
        {
            Assert.True(made.Code == 0, "ZFS pool: " + made.Output);
            File.WriteAllText(Path.Combine(source, "notes.txt"), "before");
            File.WriteAllText(Path.Combine(source, "inner", "deep.txt"), "inner before");
            using var helper = new RootHelper(Path.Combine(ws.Root, "app"));
            Assert.True(UnixFileSnapshots.Possible(source));
            string target, innerTarget;
            using (var session = await UnixFileSnapshots.OpenAsync(helper.Program, source, TestContext.Current.CancellationToken))
            {
                Assert.Empty(session.Errors);
                Assert.True(session.Snapshotted, string.Join(" | ", session.Notes));
                target = session.Maps.Single(m => m.Source == source).Target;
                innerTarget = session.Maps.Single(m => m.Source == Path.Combine(source, "inner")).Target;
                Assert.Contains("/.zfs/snapshot/", target);
                File.WriteAllText(Path.Combine(source, "notes.txt"), "after");
                File.WriteAllText(Path.Combine(source, "inner", "deep.txt"), "inner after");
                Assert.Equal("before", File.ReadAllText(Path.Combine(target, "notes.txt")));
                Assert.Equal("inner before", File.ReadAllText(Path.Combine(innerTarget, "deep.txt")));
                Assert.ThrowsAny<IOException>(() => File.WriteAllText(Path.Combine(target, "notes.txt"), "x"));
            }
            var until = DateTime.UtcNow.AddSeconds(30);
            string Snapshots() => UnixBackgroundService.Run("sudo", "-n", "zfs", "list", "-H", "-t", "snapshot", "-o", "name", "-r", pool).Output;
            while (Snapshots().Contains("@bs", StringComparison.Ordinal) && DateTime.UtcNow < until)
                await Task.Delay(200, TestContext.Current.CancellationToken);
            Assert.DoesNotContain("@bs", Snapshots());
        }
        finally { Sudo($"zpool destroy -f {pool}; rm -f {Q(image)}"); }
    }

    [Fact]
    public async Task Linux_a_disk_without_snapshots_is_read_as_it_is_and_says_so()
    {
        if (!OperatingSystem.IsLinux() || !CanSudo) Assert.Skip("Linux runners with passwordless sudo only.");
        using var ws = new TempWorkspace("u338-ext4");
        var mount = UnixFileSnapshots.LinuxMount.Containing(UnixFileSnapshots.LinuxMount.Read(), UnixFileSnapshots.RealPath(ws.Root))!;
        if (mount.Type is "btrfs" or "zfs" || UnixFileSnapshots.IsLvm(mount.Source)) Assert.Skip("This runner's disk has snapshots.");
        if (Blksnap.Available()) Assert.Skip("blksnap is installed here (the blksnap test installs it): this disk has snapshots.");
        Assert.False(UnixFileSnapshots.Possible(ws.Root));
        using var helper = new RootHelper(Path.Combine(ws.Root, "app"));
        using var session = await UnixFileSnapshots.OpenAsync(helper.Program, ws.Root, TestContext.Current.CancellationToken);
        Assert.False(session.Snapshotted);
        Assert.Empty(session.Flags);
        Assert.Empty(session.Errors);
        Assert.Contains(session.Notes, n => n.Contains("read as they are", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Mac_apfs_a_file_changed_after_the_snapshot_is_read_as_it_was_and_the_snapshot_goes()
    {
        if (!OperatingSystem.IsMacOS() || !CanSudo) Assert.Skip("Mac runners with passwordless sudo only.");
        if (MacNoSnapshots.Value is { } why) Assert.Skip(why);
        using var ws = new TempWorkspace("u338-apfs");
        var source = Path.Combine(ws.Root, "data");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "notes.txt"), "before");
        Assert.True(UnixFileSnapshots.Possible(source));
        using var helper = new RootHelper(Path.Combine(ws.Root, "app"));
        string target;
        using (var session = await UnixFileSnapshots.OpenAsync(helper.Program, source, TestContext.Current.CancellationToken))
        {
            Assert.Empty(session.Errors);
            Assert.True(session.Snapshotted, string.Join(" | ", session.Notes));
            target = session.Maps.Single(m => m.Source == source).Target;
            File.WriteAllText(Path.Combine(source, "notes.txt"), "after");
            Assert.Equal("before", File.ReadAllText(Path.Combine(target, "notes.txt")));
        }
        var until = DateTime.UtcNow.AddSeconds(30);
        while (Directory.Exists(target) && DateTime.UtcNow < until) await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.False(Directory.Exists(target));
    }

    /// <summary>The whole backup, as a scheduled run does it: the file is
    /// changed the moment the snapshot is taken, and the backup holds the
    /// version from before, under the source's own path.</summary>
    [Fact]
    public async Task A_backup_with_snapshots_saves_the_file_as_it_was_when_the_backup_started()
    {
        if (OperatingSystem.IsWindows() || !CanSudo) Assert.Skip("macOS and Linux runners with passwordless sudo only.");
        if (OperatingSystem.IsMacOS() && MacNoSnapshots.Value is { } why) Assert.Skip(why);
        Action? unmount = null;
        await using var rig = new ResticRig("u338-backup", source =>
        {
            if (OperatingSystem.IsLinux()) unmount = MountBtrfs(source + ".img", source);
            File.WriteAllText(Path.Combine(source, "notes.txt"), "as it was");
        });
        var saved = UnixFileSnapshots.Program;
        try
        {
            using var helper = new RootHelper(rig.Workspace.Sub("app"));
            UnixFileSnapshots.Program = helper.Program;
            rig.Backup.UseVss = true;
            var changed = false;
            var run = await rig.Engine.BackupPruneCheckAsync(rig.Backup, rig.Source, rig.Destination, "default", TestContext.Current.CancellationToken, line =>
            {
                rig.Log.Enqueue(line);
                if (line.StartsWith("[setup] Snapshot on", StringComparison.Ordinal) && !changed)
                {
                    File.WriteAllText(Path.Combine(rig.Source, "notes.txt"), "changed during the backup");
                    changed = true;
                }
            });
            var log = string.Join("\n", rig.Log);
            Assert.True(run.Status == BackupRunStatus.Success, run.Summary + "\n" + log);
            Assert.True(changed, log);
            Assert.Contains(rig.Ran("backup").Single().Command.Trailing, a => a == "--snapshot-map");
            var id = MaintenanceRecords.RememberedSnapshot(rig.PlanId)!;
            var dumped = await rig.ResticAsync("dump", id, rig.Source.TrimEnd('/') + "/notes.txt");
            // The captured output ends with a line break of its own.
            Assert.Equal("as it was", dumped.Output.TrimEnd('\n'));
            var snapshots = await rig.ResticAsync("snapshots", "--json", id);
            // Recorded under the source's own path, not the snapshot's (only
            // its exclusions name the snapshot folder).
            var paths = System.Text.Json.JsonDocument.Parse(snapshots.Output).RootElement[0].GetProperty("paths")
                .EnumerateArray().Select(p => p.GetString()).ToArray();
            Assert.Equal(new[] { rig.Source.TrimEnd('/') }, paths);
            Assert.Equal("changed during the backup", File.ReadAllText(Path.Combine(rig.Source, "notes.txt")));
        }
        finally
        {
            UnixFileSnapshots.Program = saved;
            unmount?.Invoke();
        }
    }

    /// <summary>A Mac whose snapshot fails (GitHub's): the helper is reached
    /// and answers why, the backup saves the files as they are, and the run
    /// is a warning that says so, not "this disk isn't APFS".</summary>
    [Fact]
    public async Task Mac_a_snapshot_that_fails_makes_the_run_a_warning_and_the_files_are_still_saved()
    {
        if (!OperatingSystem.IsMacOS() || !CanSudo) Assert.Skip("Mac runners with passwordless sudo only.");
        if (MacNoSnapshots.Value is null) Assert.Skip("This Mac makes snapshots: the backup test above covers it.");
        await using var rig = new ResticRig("u338-mac-fails", source => File.WriteAllText(Path.Combine(source, "notes.txt"), "as it is"));
        var saved = UnixFileSnapshots.Program;
        try
        {
            using var helper = new RootHelper(rig.Workspace.Sub("app"));
            UnixFileSnapshots.Program = helper.Program;
            Assert.True(UnixFileSnapshots.Possible(rig.Source));
            rig.Backup.UseVss = true;
            var run = await rig.Engine.BackupPruneCheckAsync(rig.Backup, rig.Source, rig.Destination, "default", TestContext.Current.CancellationToken, rig.Log.Enqueue);
            var log = string.Join("\n", rig.Log);
            Assert.True(run.Status == BackupRunStatus.Warning, run.Summary + "\n" + log);
            Assert.Contains(run.Warnings, w => w.Contains("tmutil", StringComparison.Ordinal));
            Assert.DoesNotContain(ResticEngine.UnixSnapshotNotPossible, log);
            Assert.DoesNotContain(rig.Ran("backup").Single().Command.Trailing, a => a == "--snapshot-map");
            var id = MaintenanceRecords.RememberedSnapshot(rig.PlanId)!;
            var dumped = await rig.ResticAsync("dump", id, rig.Source.TrimEnd('/') + "/notes.txt");
            Assert.Equal("as it is", dumped.Output.TrimEnd('\n'));
        }
        finally
        {
            UnixFileSnapshots.Program = saved;
        }
    }
}
