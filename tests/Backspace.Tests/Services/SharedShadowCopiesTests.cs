using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Services.Platform;
using Backspace.Services.Platform.Windows;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// U382 (owner, 11 December 2026, on U296: "both done"): the backups that
/// start together read one shadow copy of the drive, which the background
/// service makes, instead of each making its own. Windows holds writes to the
/// drive while it makes one, and the window froze for each (U296).
/// </summary>
public sealed class SharedShadowCopiesTests
{
    private sealed class FakeCopy(string volume, string device, DateTime madeUtc) : SharedShadowCopies.IShadowCopy
    {
        public string Volume => volume;
        public string Device => device;
        public DateTime MadeUtc => madeUtc;
        public bool Usable { get; set; } = true;
        public int Disposed;
        public void Dispose() => Interlocked.Increment(ref Disposed);
    }

    private sealed class Maker
    {
        internal readonly ConcurrentQueue<FakeCopy> Made = new();
        internal Func<DateTime> Clock = () => DateTime.UtcNow;
        internal TimeSpan Delay = TimeSpan.Zero;
        internal Exception? Fail;

        internal async Task<SharedShadowCopies.IShadowCopy> Make(string volume, CancellationToken ct)
        {
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
            if (Fail is { } fail) { Fail = null; throw fail; }
            var copy = new FakeCopy(volume, @"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy" + (Made.Count + 1), Clock());
            Made.Enqueue(copy);
            return copy;
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Backups_that_start_together_read_one_shadow_copy_removed_after_the_last()
    {
        var now = new DateTime(2026, 12, 4, 6, 0, 0, DateTimeKind.Utc);
        var maker = new Maker { Clock = () => now };
        var pool = new SharedShadowCopies(maker.Make, () => now);
        var first = await pool.AcquireAsync(@"C:\", Ct);
        now = now.AddMinutes(1);
        var second = await pool.AcquireAsync(@"c:\", Ct);
        Assert.Single(maker.Made);
        Assert.False(first.Shared);
        Assert.True(second.Shared);
        Assert.Same(first.Copy, second.Copy);
        first.Dispose();
        first.Dispose();
        // Still read by the second backup.
        Assert.Equal(0, maker.Made.Single().Disposed);
        Assert.Equal(1, pool.Count);
        second.Dispose();
        Assert.Equal(1, maker.Made.Single().Disposed);
        Assert.Equal(0, pool.Count);
    }

    [Fact]
    public async Task A_backup_starting_later_another_drive_or_after_Windows_removed_it_gets_its_own()
    {
        var now = new DateTime(2026, 12, 4, 6, 0, 0, DateTimeKind.Utc);
        var maker = new Maker { Clock = () => now };
        var pool = new SharedShadowCopies(maker.Make, () => now);
        using var first = await pool.AcquireAsync(@"C:\", Ct);
        // Another drive.
        using var other = await pool.AcquireAsync(@"D:\", Ct);
        Assert.False(other.Shared);
        // Past the window: the files have moved on since it was made.
        now = now + SharedShadowCopy.SharingWindow + TimeSpan.FromSeconds(1);
        using var late = await pool.AcquireAsync(@"C:\", Ct);
        Assert.False(late.Shared);
        Assert.NotSame(first.Copy, late.Copy);
        // Windows deleted it (short of space, U374): never given again.
        ((FakeCopy)late.Copy).Usable = false;
        using var after = await pool.AcquireAsync(@"C:\", Ct);
        Assert.False(after.Shared);
        Assert.Equal(4, maker.Made.Count);
    }

    [Fact]
    public async Task A_backup_that_asks_while_one_is_being_made_waits_and_reads_it()
    {
        var maker = new Maker { Delay = TimeSpan.FromMilliseconds(300) };
        var pool = new SharedShadowCopies(maker.Make);
        var both = await Task.WhenAll(pool.AcquireAsync(@"C:\", Ct), pool.AcquireAsync(@"C:\", Ct));
        Assert.Single(maker.Made);
        Assert.Single(both, l => l.Shared);
        foreach (var lease in both) lease.Dispose();
        Assert.Equal(1, maker.Made.Single().Disposed);
    }

    [Fact]
    public async Task A_shadow_copy_that_fails_leaves_nothing_and_the_next_backup_tries_again()
    {
        var maker = new Maker { Fail = new VssException("DoSnapshotSet", unchecked((int)0x8004231F)) };
        var pool = new SharedShadowCopies(maker.Make);
        var failed = await Assert.ThrowsAsync<VssException>(() => pool.AcquireAsync(@"C:\", Ct));
        Assert.Contains("not enough space for shadow copies", failed.Message);
        Assert.Equal(0, pool.Count);
        using var next = await pool.AcquireAsync(@"C:\", Ct);
        Assert.False(next.Shared);
        Assert.Single(maker.Made);
    }

    /// <summary>A device's root folder, as a shadow copy's is named, is seen
    /// there. Directory.Exists says no to every one (it drops the final
    /// backslash), so the real service never shared a shadow copy: the fakes
    /// above say "usable" themselves and couldn't show it (installed-service
    /// test on GitHub, 12 December 2026).</summary>
    [Fact]
    public void A_shadow_copys_root_is_seen_where_Directory_Exists_says_no()
    {
        PlatformTest.WindowsOnly("shadow copies");
        var name = new System.Text.StringBuilder(260);
        Assert.NotEqual(0u, QueryDosDeviceW(Path.GetPathRoot(Environment.SystemDirectory)!.TrimEnd('\\'), name, 260));
        var device = @"\\?\GLOBALROOT" + name;   // \\?\GLOBALROOT\Device\HarddiskVolumeN, like a shadow copy's
        Assert.True(ShadowCopyHolder.RootExists(device));
        Assert.True(ShadowCopyHolder.RootExists(device + @"\"));
        Assert.False(ShadowCopyHolder.RootExists(@"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy987654"));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint QueryDosDeviceW(string device, System.Text.StringBuilder target, int max);

    [Fact]
    public void A_source_is_found_on_its_drive_and_in_the_shadow_copy()
    {
        PlatformTest.WindowsOnly("drive letters and shadow copies");
        using var workspace = new TempWorkspace("u382-locate");
        var folder = workspace.Sub("photos");
        var (volume, below, reason) = SharedShadowCopies.Locate(folder);
        Assert.Null(reason);
        Assert.Equal(Path.GetPathRoot(folder), volume, ignoreCase: true);
        Assert.Equal(folder[(volume!.Length - 1)..], below);
        Assert.Equal(@"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy7" + below,
            SharedShadowCopies.Target(@"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy7", below));
        // The whole drive: the shadow copy's root.
        var root = Path.GetPathRoot(folder)!;
        var whole = SharedShadowCopies.Locate(root);
        Assert.Equal(root, whole.Volume, ignoreCase: true);
        Assert.Equal(@"\", whole.Below);
        Assert.Null(whole.Reason);
        Assert.Equal(@"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy7\", SharedShadowCopies.Target(@"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy7\", @"\"));
        // A network folder: its backup has restic make its own, as before.
        var network = SharedShadowCopies.Locate(@"\\server\share\photos");
        Assert.Null(network.Volume);
        Assert.Contains("network", network.Reason);
    }

    [Fact]
    public void Restic_reads_the_shadow_copy_under_the_sources_path_dated_when_it_was_made()
    {
        var made = new DateTime(2026, 12, 4, 6, 0, 3, DateTimeKind.Utc);
        using var copy = new SharedShadowCopy([(@"C:\a=b", @"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy3\a=b")], made, shared: true, hold: null);
        Assert.Equal(new[]
        {
            "--snapshot-map", @"C:\\a\=b=\\\\?\\GLOBALROOT\\Device\\HarddiskVolumeShadowCopy3\\a\=b",
            "--time", made.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
        }, copy.Flags.ToArray());
        Assert.Contains("for a backup that started just before this one: this one reads it too", copy.Describe(@"C:\a=b"));
        using var own = new SharedShadowCopy([(@"C:\", @"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy3\")], made, shared: false, hold: null);
        Assert.Contains("backups starting in the next 5 minutes read it too", own.Describe(@"C:\"));
    }

    /// <summary>The service's side and a backup's, over a pipe: the second
    /// backup gets the same shadow copy, which goes once both have closed.</summary>
    [Fact]
    public async Task Over_the_pipe_two_backups_share_it_and_closing_both_lets_it_go()
    {
        PlatformTest.WindowsOnly("the background service's pipe");
        using var workspace = new TempWorkspace("u382-pipe");
        var source = workspace.Sub("documents");
        var maker = new Maker();
        var pool = new SharedShadowCopies(maker.Make);
        var first = await AskOverPipeAsync(pool, source);
        var second = await AskOverPipeAsync(pool, source);
        Assert.Single(maker.Made);
        var device = maker.Made.Single().Device;
        var (volume, below, _) = SharedShadowCopies.Locate(source);
        Assert.Equal(new[] { (source, device + below) }, first.Copy.Maps);
        Assert.False(first.Copy.Shared);
        Assert.True(second.Copy.Shared);
        first.Copy.Dispose();
        await Task.Delay(200, Ct);
        Assert.Equal(0, maker.Made.Single().Disposed);
        second.Copy.Dispose();
        await Task.WhenAll(first.Served, second.Served).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(1, maker.Made.Single().Disposed);
        Assert.NotNull(volume);
    }

    [Fact]
    public async Task Over_the_pipe_a_shadow_copy_that_fails_says_why()
    {
        PlatformTest.WindowsOnly("the background service's pipe");
        using var workspace = new TempWorkspace("u382-pipe-fails");
        var maker = new Maker { Fail = new VssException("DoSnapshotSet", unchecked((int)0x8004230C)) };
        var pool = new SharedShadowCopies(maker.Make);
        var failed = await Assert.ThrowsAsync<IOException>(() => AskOverPipeAsync(pool, workspace.Sub("music")));
        Assert.Contains("does not support shadow copies", failed.Message);
        Assert.Equal(0, pool.Count);
    }

    private static async Task<(SharedShadowCopy Copy, Task Served)> AskOverPipeAsync(SharedShadowCopies pool, string source)
    {
        var name = "backspace-u382-test-" + Guid.NewGuid().ToString("N");
        var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var accepted = server.WaitForConnectionAsync(Ct);
        await client.ConnectAsync(Ct);
        await accepted;
        var served = pool.ServeOneAsync(server, CancellationToken.None);
        try { return (await SharedShadowCopies.Client.AskAsync(client, source, Ct), served); }
        catch { await served.WaitAsync(TimeSpan.FromSeconds(10)); throw; }
    }

    // ───────────────────────── the backup itself ─────────────────────────

    private sealed class FakeSharing(string source, string frozen, DateTime madeUtc) : ISharedShadowCopies
    {
        internal int Released;
        internal Exception? Fail;
        public Task<SharedShadowCopy> OpenAsync(string sourcePath, CancellationToken ct)
        {
            // Only this test's backup: another test's runs as before.
            if (Fail is { } fail) return Task.FromException<SharedShadowCopy>(fail);
            if (!string.Equals(sourcePath, source, StringComparison.OrdinalIgnoreCase)) return Task.FromException<SharedShadowCopy>(new IOException("not this test's source"));
            return Task.FromResult(new SharedShadowCopy([(source, frozen)], madeUtc, shared: true, new Release(this)));
        }
        private sealed class Release(FakeSharing owner) : IDisposable { public void Dispose() => Interlocked.Increment(ref owner.Released); }
    }

    /// <summary>A service backup given a shadow copy: restic reads the files
    /// from it, makes none itself, saves them under the source's own path and
    /// dates the snapshot when the shadow copy was made. A folder stands in
    /// for the shadow copy, so this runs without administrator rights.</summary>
    [Fact]
    public async Task A_backup_given_a_shadow_copy_saves_its_files_under_the_sources_path()
    {
        PlatformTest.WindowsOnly("shadow copies");
        await using var rig = new ResticRig("u382-given", source => File.WriteAllText(Path.Combine(source, "notes.txt"), "changed since"));
        var frozen = rig.Workspace.Sub("shadow-copy");
        File.WriteAllText(Path.Combine(frozen, "notes.txt"), "as it was");
        var made = DateTime.UtcNow.AddMinutes(-3);
        made = made.AddTicks(-(made.Ticks % TimeSpan.TicksPerSecond));
        var sharing = new FakeSharing(rig.Source, frozen, made);
        var saved = ResticEngine.SharedShadowCopies;
        try
        {
            ResticEngine.SharedShadowCopies = sharing;
            rig.Backup.UseVss = true;
            var run = await rig.Engine.BackupPruneCheckAsync(rig.Backup, rig.Source, rig.Destination, "default", Ct, rig.Log.Enqueue);
            var log = string.Join("\n", rig.Log);
            Assert.True(run.Status == BackupRunStatus.Success, run.Summary + "\n" + log);
            var trailing = rig.Ran("backup").Single().Command.Trailing;
            Assert.Contains("--snapshot-map", trailing);
            Assert.DoesNotContain("--use-fs-snapshot", trailing);
            Assert.DoesNotContain(trailing, a => a.StartsWith("vss.", StringComparison.Ordinal));
            Assert.Contains("[setup] Shadow copy of", log);
            Assert.Equal(1, sharing.Released);
            var id = MaintenanceRecords.RememberedSnapshot(rig.PlanId)!;
            // restic names Windows paths in a snapshot as /C/Users/….
            var dumped = await rig.ResticAsync("dump", id, "/" + rig.Source[0] + rig.Source[2..].Replace('\\', '/') + "/notes.txt");
            Assert.Equal("as it was", dumped.Output.TrimEnd('\r', '\n'));
            var snapshot = JsonDocument.Parse((await rig.ResticAsync("snapshots", "--json", id)).Output).RootElement[0];
            Assert.Equal(new[] { rig.Source.TrimEnd('\\') }, snapshot.GetProperty("paths").EnumerateArray().Select(p => p.GetString()).ToArray());
            Assert.Equal(made, DateTimeOffset.Parse(snapshot.GetProperty("time").GetString()!, System.Globalization.CultureInfo.InvariantCulture).UtcDateTime);
            Assert.Equal("changed since", File.ReadAllText(Path.Combine(rig.Source, "notes.txt")));
        }
        finally { ResticEngine.SharedShadowCopies = saved; }
    }

    [Fact]
    public async Task Without_the_services_shadow_copy_restic_makes_its_own_as_before()
    {
        PlatformTest.WindowsOnly("shadow copies");
        await using var rig = new ResticRig("u382-fallback", source => File.WriteAllText(Path.Combine(source, "notes.txt"), "as it is"));
        var sharing = new FakeSharing(rig.Source, rig.Source, DateTime.UtcNow) { Fail = new IOException("The background service's shadow copies could not be reached.") };
        var saved = ResticEngine.SharedShadowCopies;
        try
        {
            ResticEngine.SharedShadowCopies = sharing;
            rig.Backup.UseVss = true;
            await rig.Engine.BackupPruneCheckAsync(rig.Backup, rig.Source, rig.Destination, "default", Ct, rig.Log.Enqueue);
            var log = string.Join("\n", rig.Log);
            var trailing = rig.Ran("backup").Single().Command.Trailing;
            Assert.Contains("--use-fs-snapshot", trailing);
            Assert.DoesNotContain("--snapshot-map", trailing);
            Assert.Contains("[setup] No shared shadow copy (The background service's shadow copies could not be reached): restic makes this backup's own.", log);
        }
        finally { ResticEngine.SharedShadowCopies = saved; }
    }

    /// <summary>The real thing, where this test runs as an administrator
    /// (GitHub's Windows machines): the holder process makes a shadow copy of
    /// the drive, a second backup is given the same one, restic reads the file
    /// as it was when the copy was made, and the copy is gone afterwards.</summary>
    [Fact]
    public async Task Administrator_a_real_shadow_copy_is_shared_read_by_restic_and_removed()
    {
        PlatformTest.WindowsOnly("shadow copies");
        Assert.SkipUnless(PlatformInfo.IsProcessElevated, "Making a shadow copy needs administrator rights (GitHub's Windows machines have them).");
        var holder = Path.Combine(AppContext.BaseDirectory, "Backspace.exe");
        Assert.True(File.Exists(holder), holder);
        await using var rig = new ResticRig("u382-real", source => File.WriteAllText(Path.Combine(source, "notes.txt"), "as it was"));
        var pool = new SharedShadowCopies(SharedShadowCopies.HolderMaker(holder));
        var sharing = new PipeSharing(pool);
        var saved = ResticEngine.SharedShadowCopies;
        try
        {
            ResticEngine.SharedShadowCopies = sharing;
            rig.Backup.UseVss = true;
            var changed = false;
            var run = await rig.Engine.BackupPruneCheckAsync(rig.Backup, rig.Source, rig.Destination, "default", Ct, line =>
            {
                rig.Log.Enqueue(line);
                if (!changed && line.StartsWith("[setup] Shadow copy of", StringComparison.Ordinal))
                {
                    // After the shadow copy, before restic reads.
                    File.WriteAllText(Path.Combine(rig.Source, "notes.txt"), "changed during the backup");
                    changed = true;
                    // Another backup starting now is given the same one.
                    var other = sharing.OpenAsync(rig.Source, Ct).GetAwaiter().GetResult();
                    rig.Log.Enqueue("second: " + other.Shared + " " + other.Maps[0].Target);
                    other.Dispose();
                }
            });
            var log = string.Join("\n", rig.Log);
            Assert.True(run.Status == BackupRunStatus.Success, run.Summary + "\n" + log);
            Assert.True(changed, log);
            var trailing = rig.Ran("backup").Single().Command.Trailing;
            var map = trailing[trailing.ToList().IndexOf("--snapshot-map") + 1];
            Assert.Contains("HarddiskVolumeShadowCopy", map);
            Assert.DoesNotContain("--use-fs-snapshot", trailing);
            var device = map[(map.IndexOf('=', StringComparison.Ordinal) + 1)..].Replace(@"\\", @"\");
            device = device[..device.IndexOf(@"\", device.IndexOf("HarddiskVolumeShadowCopy", StringComparison.Ordinal), StringComparison.Ordinal)];
            Assert.Contains("second: True " + device, log);
            var id = MaintenanceRecords.RememberedSnapshot(rig.PlanId)!;
            Assert.Equal("as it was", (await rig.ResticAsync("dump", id, "/" + rig.Source[0] + rig.Source[2..].Replace('\\', '/') + "/notes.txt")).Output.TrimEnd('\r', '\n'));
            var snapshot = JsonDocument.Parse((await rig.ResticAsync("snapshots", "--json", id)).Output).RootElement[0];
            Assert.Equal(new[] { rig.Source.TrimEnd('\\') }, snapshot.GetProperty("paths").EnumerateArray().Select(p => p.GetString()).ToArray());
            // Let go by the last backup reading it: the holder ends and Windows removes it.
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while ((pool.Count > 0 || ShadowCopyHolder.RootExists(device)) && DateTime.UtcNow < deadline) await Task.Delay(250, Ct);
            Assert.Equal(0, pool.Count);
            Assert.False(ShadowCopyHolder.RootExists(device), device + " is still there");
        }
        finally
        {
            ResticEngine.SharedShadowCopies = saved;
            pool.Clear();
        }
    }

    /// <summary>The service's pipe, in this process.</summary>
    private sealed class PipeSharing(SharedShadowCopies pool) : ISharedShadowCopies
    {
        public async Task<SharedShadowCopy> OpenAsync(string sourcePath, CancellationToken ct) => (await AskOverPipeAsync(pool, sourcePath)).Copy;
    }
}
