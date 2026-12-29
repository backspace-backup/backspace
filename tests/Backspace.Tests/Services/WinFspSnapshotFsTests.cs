using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Services.WebDav;
using Backspace.Services.WinFsp;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

public sealed class WinFspSnapshotFsTests
{
    /// <summary>U463: WinFsp takes a request's buffer back after its own limit,
    /// so a read still waiting is answered with an error before that.</summary>
    [Fact]
    public async Task A_read_whose_bytes_never_come_is_answered_before_WinFsp_gives_it_up()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var workspace = new TempWorkspace("late-read", vault: false);
        Assert.True(new WinFspSnapshotFs(new DirectorySnapshotTreeProvider(workspace.Root)).LongestWait < TimeSpan.FromMilliseconds(WinFspSnapshotFs.IrpTimeoutMs));
        Assert.True(WinFspSnapshotFs.LongestWaitNotRaised < TimeSpan.FromMinutes(5));
        using var done = new CancellationTokenSource();
        var file = ProgressiveFile.Start(workspace.Sub("partial"), Path.Combine(workspace.Root, "final"), 1000,
            (_, ct) => Task.Delay(Timeout.Infinite, ct), done.Token, TimeSpan.FromMinutes(1), _ => { });
        using var reader = file.TryOpenReader()!;
        var fs = new WinFspSnapshotFs(new DirectorySnapshotTreeProvider(workspace.Root)) { LongestWait = TimeSpan.FromMilliseconds(200) };
        await Assert.ThrowsAsync<TimeoutException>(() => fs.ReadInTimeAsync(file, 0, new byte[10], "film.mkv").WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None));
        done.Cancel();
    }

    /// <summary>U343: a laptop on 1.2.1 crashed with an access violation in
    /// SendReadResponse. A read still downloading was cancelled by the
    /// unmount and answered the host after WinFsp had freed it. Late answers
    /// now stop at the unmount, and the unmount waits for one in progress.</summary>
    [Fact]
    public async Task A_late_read_never_answers_a_file_system_that_is_unmounted()
    {
        if (!OperatingSystem.IsWindows()) return;
        var fs = new WinFspSnapshotFs(new DirectorySnapshotTreeProvider(Path.GetTempPath()));
        var buffer = Marshal.AllocHGlobal(4);
        try
        {
            var sent = new List<(int Status, uint Bytes)>();
            Assert.True(fs.Answer((s, n) => sent.Add((s, n)), [1, 2, 3, 4], buffer, 4, 0));
            Assert.Equal([(0, 4u)], sent);
            Assert.Equal(3, Marshal.ReadByte(buffer, 2));

            // An answer in progress holds the unmount until it is sent.
            using var answering = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var slow = Task.Run(() => fs.Answer((_, _) => { answering.Set(); release.Wait(); }, [9], buffer, 1, 0));
            Assert.True(answering.Wait(TimeSpan.FromSeconds(5)));
            var unmount = Task.Run(() => fs.Unmounted(null!));
            Assert.False(unmount.Wait(300), "the unmount went ahead while a read was being answered");
            release.Set();
            Assert.True(await slow);
            await unmount.WaitAsync(TimeSpan.FromSeconds(5));

            // After the unmount, nothing is copied and nothing is sent.
            Marshal.WriteByte(buffer, 0, 0);
            var late = false;
            Assert.False(fs.Answer((_, _) => late = true, [7], buffer, 1, unchecked((int)0xC0000120)));
            Assert.False(late);
            Assert.Equal(0, Marshal.ReadByte(buffer, 0));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [Fact]
    public async Task Concurrent_reads_on_one_handle_keep_their_requested_offsets()
    {
        if (!OperatingSystem.IsWindows()) return;
        var bytes = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
        using var stream = new OverlappingSeekStream(bytes);
        var fs = new WinFspSnapshotFs(new StreamProvider(stream));
        Assert.Equal(0, fs.Open("\\content.bin", 0, 0, out var node, out var handle, out _, out _));
        try
        {
            var first = Task.Factory.StartNew(() => Read(0), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.True(stream.FirstSeek.Wait(TimeSpan.FromSeconds(5)));
            var second = Task.Factory.StartNew(() => Read(32), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.Equal(bytes.Take(8), await first);
            Assert.Equal(bytes.Skip(32).Take(8), await second);
        }
        finally { fs.Close(node!, handle!); }

        byte[] Read(ulong offset)
        {
            var buffer = Marshal.AllocHGlobal(8);
            try
            {
                Assert.Equal(0, fs.Read(node!, handle!, buffer, offset, 8, out var read));
                Assert.Equal(8u, read);
                var actual = new byte[8]; Marshal.Copy(buffer, actual, 0, 8); return actual;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    /// <summary>U438: Windows has no file date before 1601. A file with an
    /// earlier one, or none, kept every file beside it from being listed.</summary>
    [Fact]
    public void A_file_dated_before_1601_does_not_hide_its_folder()
    {
        if (!OperatingSystem.IsWindows()) return;
        var ordinary = new DateTime(2026, 12, 22, 7, 0, 0, DateTimeKind.Utc);
        var fs = new WinFspSnapshotFs(new DatedProvider(new("a.txt", false, 1, default), new("b.txt", false, 1, new DateTime(1200, 1, 1, 0, 0, 0, DateTimeKind.Utc)), new("c.txt", false, 1, ordinary)));
        Assert.Equal(0, fs.Open("\\", 0, 0, out var node, out var handle, out _, out _));
        object? context = null;
        var listed = new List<(string? Name, ulong Written)>();
        while (fs.ReadDirectoryEntry(node!, handle!, null, null, ref context, out var name, out var info)) listed.Add((name, info.LastWriteTime));
        fs.Close(node!, handle!);
        Assert.Equal([("a.txt", 0UL), ("b.txt", 0UL), ("c.txt", (ulong)ordinary.ToFileTimeUtc())], listed);
    }

    private sealed class DatedProvider(params WebDavEntry[] files) : ISnapshotTreeProvider
    {
        public Task<IReadOnlyList<WebDavEntry>?> ListAsync(string path, CancellationToken ct) => Task.FromResult<IReadOnlyList<WebDavEntry>?>(files);
        public Task<WebDavEntry?> StatAsync(string path, CancellationToken ct) => Task.FromResult(path.Length == 0 ? new WebDavEntry("", true, 0, default) : files.FirstOrDefault(f => f.RelativePath == path));
        public Task<Stream> OpenAsync(string path, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class OverlappingSeekStream(byte[] data) : MemoryStream(data)
    {
        private int _seeks;
        public ManualResetEventSlim FirstSeek { get; } = new();
        private readonly ManualResetEventSlim _secondSeek = new();
        public override long Position
        {
            get => base.Position;
            set
            {
                base.Position = value;
                if (Interlocked.Increment(ref _seeks) == 1)
                {
                    FirstSeek.Set();
                    // Without the per-handle read lock, the second request
                    // moves Position before the first request consumes bytes.
                    _secondSeek.Wait(TimeSpan.FromSeconds(2));
                }
                else _secondSeek.Set();
            }
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { FirstSeek.Dispose(); _secondSeek.Dispose(); }
            base.Dispose(disposing);
        }
    }

    private sealed class StreamProvider(Stream stream) : ISnapshotTreeProvider
    {
        public Task<IReadOnlyList<WebDavEntry>?> ListAsync(string path, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WebDavEntry>?>(Array.Empty<WebDavEntry>());
        public Task<WebDavEntry?> StatAsync(string path, CancellationToken ct) =>
            Task.FromResult<WebDavEntry?>(new WebDavEntry(path, false, stream.Length, DateTime.UtcNow));
        public Task<Stream> OpenAsync(string path, CancellationToken ct) => Task.FromResult(stream);
    }

    [Fact]
    public void Directory_requests_restart_and_resume_without_losing_an_unreturned_entry()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var workspace = new TempWorkspace();
        var source = workspace.Sub("source");
        foreach (var name in new[] { "Alpha.txt", "Beta.txt", "Gamma.txt" })
            File.WriteAllText(Path.Combine(source, name), name);
        var fs = new WinFspSnapshotFs(new DirectorySnapshotTreeProvider(source));
        Assert.Equal(0, fs.Open("\\", 0, 0, out var node, out var handle, out _, out _));
        try
        {
            object? context = null;
            Assert.True(fs.ReadDirectoryEntry(node!, handle!, null, null, ref context, out var first, out _));
            Assert.Equal("Alpha.txt", first);
            // The base class fetches an entry before checking whether it fits
            // in Windows' buffer. Beta was fetched but NOT returned to Windows.
            Assert.True(fs.ReadDirectoryEntry(node!, handle!, null, null, ref context, out var unreturned, out _));
            Assert.Equal("Beta.txt", unreturned);
            context = null;
            Assert.Equal(new[] { "Beta.txt", "Gamma.txt" }, Read("Alpha.txt", ref context));
            // FindNext/FindFirst can restart on the same open directory handle.
            context = null;
            Assert.Equal(new[] { "Alpha.txt", "Beta.txt", "Gamma.txt" }, Read(null, ref context));
            context = null;
            Assert.Empty(Read("Gamma.txt", ref context));
        }
        finally { fs.Close(node!, handle!); }

        List<string> Read(string? marker, ref object? context)
        {
            var names = new List<string>();
            while (fs.ReadDirectoryEntry(node!, handle!, null, marker, ref context, out var name, out _))
                names.Add(name!);
            return names;
        }
    }
}
