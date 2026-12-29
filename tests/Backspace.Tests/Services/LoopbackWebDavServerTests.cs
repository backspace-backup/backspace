using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Services.Platform.Unix;
using Backspace.Services.WebDav;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U333 (owner, 7 December 2026: "Address ALL the gaps"): a backup
/// couldn't be opened as a drive on macOS and Linux. The tree is served over
/// WebDAV on 127.0.0.1 and mounted by the system.</summary>
public sealed class LoopbackWebDavServerTests
{
    private static (TempWorkspace Ws, string Root) Tree()
    {
        var ws = new TempWorkspace("webdav");
        var root = Path.Combine(ws.Root, "tree");
        Directory.CreateDirectory(Path.Combine(root, "Photos 2026"));
        File.WriteAllText(Path.Combine(root, "Photos 2026", "été & co.txt"), "0123456789");
        File.WriteAllText(Path.Combine(root, "notes.txt"), "hello");
        return (ws, root);
    }

    [Fact]
    public async Task It_lists_reads_ranges_and_refuses_changes()
    {
        var (ws, root) = Tree();
        using var _ = ws;
        await using var server = new LoopbackWebDavServer(new DirectorySnapshotTreeProvider(root));
        server.Start();
        using var http = new HttpClient();

        var list = new HttpRequestMessage(new HttpMethod("PROPFIND"), server.Url);
        list.Headers.Add("Depth", "1");
        var listed = await http.SendAsync(list);
        Assert.Equal(207, (int)listed.StatusCode);
        var xml = await listed.Content.ReadAsStringAsync();
        Assert.Contains("<D:href>/" + server.Secret + "/Photos%202026/</D:href>", xml);
        Assert.Contains("<D:collection />", xml);
        Assert.Contains("<D:getcontentlength>5</D:getcontentlength>", xml);

        var inner = new HttpRequestMessage(new HttpMethod("PROPFIND"), server.Url + "Photos%202026/");
        inner.Headers.Add("Depth", "1");
        var innerXml = await (await http.SendAsync(inner)).Content.ReadAsStringAsync();
        Assert.Contains("/Photos%202026/%C3%A9t%C3%A9%20%26%20co.txt</D:href>", innerXml);

        Assert.Equal("0123456789", await http.GetStringAsync(server.Url + "Photos%202026/%C3%A9t%C3%A9%20%26%20co.txt"));
        var part = new HttpRequestMessage(HttpMethod.Get, server.Url + "Photos%202026/%C3%A9t%C3%A9%20%26%20co.txt");
        part.Headers.Add("Range", "bytes=3-5");
        var ranged = await http.SendAsync(part);
        Assert.Equal(HttpStatusCode.PartialContent, ranged.StatusCode);
        Assert.Equal("345", await ranged.Content.ReadAsStringAsync());
        Assert.Equal("bytes 3-5/10", ranged.Content.Headers.GetValues("Content-Range").Single());

        // Read-only, whatever the client tries.
        Assert.Equal(HttpStatusCode.Forbidden, (await http.PutAsync(server.Url + "new.txt", new StringContent("x"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.DeleteAsync(server.Url + "notes.txt")).StatusCode);
        Assert.True(File.Exists(Path.Combine(root, "notes.txt")));
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(server.Url + "missing.txt")).StatusCode);
        // Without the secret, nothing is there.
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"http://127.0.0.1:{server.Port}/notes.txt")).StatusCode);
    }

    /// <summary>Two files of a megabyte: one that can't be read, one that
    /// breaks after 200,000 bytes; and a name XML can't hold.</summary>
    private sealed class BrokenProvider : ISnapshotTreeProvider
    {
        private static readonly WebDavEntry[] Entries = [new("never.bin", false, 1_000_000, DateTime.UtcNow), new("breaks.bin", false, 1_000_000, DateTime.UtcNow), new("bad\u0001name.txt", false, 5, DateTime.UtcNow)];
        public Task<WebDavEntry?> StatAsync(string path, CancellationToken ct) => Task.FromResult(Entries.FirstOrDefault(e => e.RelativePath == path));
        public Task<IReadOnlyList<WebDavEntry>?> ListAsync(string path, CancellationToken ct) => Task.FromResult<IReadOnlyList<WebDavEntry>?>(Entries);
        public Task<Stream> OpenAsync(string path, CancellationToken ct) => Task.FromResult<Stream>(new Breaks(path == "never.bin" ? 0 : 200_000));

        private sealed class Breaks(int after) : MemoryStream(new byte[after])
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
                => await base.ReadAsync(buffer, ct) is > 0 and var read ? read : throw new IOException("The destination is gone.");
        }
    }

    /// <summary>U463: the program reading such a file waited for ever for the
    /// bytes promised. It is told, or its connection ends.</summary>
    [Fact]
    public async Task A_file_that_cannot_be_read_ends_the_request_instead_of_leaving_it_waiting()
    {
        await using var server = new LoopbackWebDavServer(new BrokenProvider());
        server.Start();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(HttpStatusCode.InternalServerError, (await http.GetAsync(server.Url + "never.bin", ct)).StatusCode);
        var part = new HttpRequestMessage(HttpMethod.Get, server.Url + "never.bin");
        part.Headers.Add("Range", "bytes=3-5");
        Assert.Equal(HttpStatusCode.InternalServerError, (await http.SendAsync(part, ct)).StatusCode);
        // Cut off half-way: an error, not a time-out (a TaskCanceledException).
        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync(server.Url + "breaks.bin", ct));
        // And the server goes on: a name with a control character hides nothing.
        var list = new HttpRequestMessage(new HttpMethod("PROPFIND"), server.Url);
        list.Headers.Add("Depth", "1");
        var listed = await http.SendAsync(list, ct);
        Assert.Equal(207, (int)listed.StatusCode);
        var xml = await listed.Content.ReadAsStringAsync(ct);
        Assert.Contains("breaks.bin</D:href>", xml);
        Assert.Contains("bad%01name.txt</D:href>", xml);
    }

    /// <summary>U438: another account can read a mount's address on macOS;
    /// without the password it gets nothing, on any request.</summary>
    [Fact]
    public async Task With_a_password_the_address_alone_opens_nothing()
    {
        var (ws, root) = Tree();
        using var _ = ws;
        await using var server = new LoopbackWebDavServer(new DirectorySnapshotTreeProvider(root), withPassword: true);
        server.Start();
        using var http = new HttpClient();
        foreach (var method in new[] { "OPTIONS", "PROPFIND", "GET", "HEAD", "PUT" })
        {
            var refused = await http.SendAsync(new HttpRequestMessage(new HttpMethod(method), server.Url + "notes.txt"));
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
            Assert.Equal("Basic", refused.Headers.WwwAuthenticate.Single().Scheme);
            Assert.DoesNotContain("hello", await refused.Content.ReadAsStringAsync());
        }
        http.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("backspace:" + new string('0', 32))));
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(server.Url + "notes.txt")).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("backspace:" + server.Password)));
        Assert.Equal("hello", await http.GetStringAsync(server.Url + "notes.txt"));
    }

    [Fact]
    public void The_password_is_written_as_macOS_reads_it()
        => Assert.Equal(new byte[] { 0, 0, 0, 2, (byte)'m', (byte)'e', 0, 0, 0, 3, (byte)'a', (byte)'b', (byte)'c', 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 },
            UnixSnapshotMountRegistry.Credentials("me", "abc"));

    /// <summary>U333: on GitHub's Linux machine the first file read through
    /// the mount got no answer. A client sends PROPFIND with an XML body,
    /// then its next request on the same connection: both are answered.</summary>
    [Fact]
    public async Task A_request_after_a_propfind_with_a_body_on_the_same_connection_is_answered()
    {
        var (ws, _) = Tree();
        using var _ws = ws;
        await using var server = new LoopbackWebDavServer(new DirectorySnapshotTreeProvider(Path.Combine(ws.Root, "tree")));
        server.Start();
        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port, TestContext.Current.CancellationToken);
        var stream = client.GetStream();
        stream.ReadTimeout = 10_000;
        var xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?><D:propfind xmlns:D=\"DAV:\"><D:allprop/></D:propfind>";
        var propfind = $"PROPFIND /{server.Secret}/ HTTP/1.1\r\nHost: 127.0.0.1:{server.Port}\r\nDepth: 1\r\nContent-Type: application/xml\r\nContent-Length: {Encoding.UTF8.GetByteCount(xml)}\r\n\r\n{xml}";
        var get = $"GET /{server.Secret}/notes.txt HTTP/1.1\r\nHost: 127.0.0.1:{server.Port}\r\nRange: bytes=0-134217727\r\n\r\n";
        await stream.WriteAsync(Encoding.UTF8.GetBytes(propfind), TestContext.Current.CancellationToken);
        var seen = new StringBuilder();
        var buffer = new byte[65536];
        async Task Until(string text)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!seen.ToString().Contains(text, StringComparison.Ordinal))
            {
                var read = await stream.ReadAsync(buffer, limit.Token);
                if (read == 0) break;
                seen.Append(Encoding.UTF8.GetString(buffer, 0, read));
            }
            Assert.Contains(text, seen.ToString());
        }
        await Until("</D:multistatus>");
        await stream.WriteAsync(Encoding.UTF8.GetBytes(get), TestContext.Current.CancellationToken);
        await Until("hello");
        Assert.Contains("206", seen.ToString()[seen.ToString().LastIndexOf("HTTP/1.1", StringComparison.Ordinal)..]);
    }

    [Theory]
    [InlineData("bytes=0-0", 10, 0, 0)]
    [InlineData("bytes=5-", 10, 5, 9)]
    [InlineData("bytes=-3", 10, 7, 9)]
    [InlineData("bytes=8-100", 10, 8, 9)]
    public void Ranges_are_read(string header, long size, long start, long end)
        => Assert.Equal((start, end), LoopbackWebDavServer.ParseRange(header, size));

    [Theory]
    [InlineData(null)]
    [InlineData("bytes=10-")]
    [InlineData("bytes=5-2")]
    [InlineData("bytes=0-1,4-5")]
    [InlineData("items=0-1")]
    public void Other_ranges_are_answered_whole_or_refused(string? header)
        => Assert.Null(LoopbackWebDavServer.ParseRange(header, 10));

    /// <summary>The real thing on GitHub's Mac (its own WebDAV client) and
    /// Linux machine (rclone through FUSE): the folder appears, a file reads
    /// back byte for byte, a change is refused, and unmounting removes it.</summary>
    [Fact]
    public async Task The_system_mounts_it_read_only_and_unmounts_it()
    {
        if (OperatingSystem.IsWindows()) return; // WinFsp's own tests cover Windows.
        Assert.Null(UnixSnapshotMountRegistry.Missing());
        if (OperatingSystem.IsLinux()) Assert.True(File.Exists(Backspace.Services.AppPaths.RcloneBinary), "rclone is missing");
        var (ws, root) = Tree();
        using var _ = ws;
        await using var server = new LoopbackWebDavServer(new DirectorySnapshotTreeProvider(root), withPassword: OperatingSystem.IsMacOS());
        server.Start();
        var folder = Path.Combine(ws.Root, "mounted");
        Directory.CreateDirectory(folder);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var rclone = await UnixSnapshotMountRegistry.MountAsync(server, folder, "Test backup", cancel.Token);
        try
        {
            Assert.True(UnixSnapshotMountRegistry.IsMountPoint(folder));
            // What other accounts can read of it (every program's arguments,
            // every mount's address) doesn't open the backup (U438).
            var seen = UnixBackgroundService.Run("ps", "-axww", "-o", "args").Output + UnixBackgroundService.Run("mount").Output;
            Assert.DoesNotContain(server.Password ?? server.Secret, seen);
            using (var other = new HttpClient())
                if (server.Password is not null) Assert.Equal(HttpStatusCode.Unauthorized, (await other.GetAsync(server.Url + "notes.txt", cancel.Token)).StatusCode);
            Assert.Equal("0123456789", File.ReadAllText(Path.Combine(folder, "Photos 2026", "été & co.txt")));
            Assert.Equal("hello", File.ReadAllText(Path.Combine(folder, "notes.txt")));
            Assert.ThrowsAny<Exception>(() => File.WriteAllText(Path.Combine(folder, "new.txt"), "x"));
            Assert.False(File.Exists(Path.Combine(root, "new.txt")));
        }
        finally
        {
            UnixSnapshotMountRegistry.Unmount(folder);
            if (rclone is not null) { rclone.WaitForExit(5000); rclone.Dispose(); }
        }
        Assert.False(UnixSnapshotMountRegistry.IsMountPoint(folder));
    }

    /// <summary>U333 (owner: "Make sure that the solution you've found as
    /// alternative for WinFSP is at least as fast and reliable"): on GitHub's
    /// Mac, macOS's WebDAV client against its NFS client (rclone serving NFS
    /// from the same tree, mounted with mount_nfs, without and then with
    /// root): the time to the first megabyte and to the whole of a 256 MiB
    /// file, and whether each reads back byte for byte. Measures; the figures
    /// go in artifacts/screenshots/u333-macos-mount-probe.txt.</summary>
    [Fact]
    public async Task Mac_webdav_and_nfs_clients_compared()
    {
        if (!OperatingSystem.IsMacOS()) Assert.Skip("macOS only.");
        var (ws, root) = Tree();
        using var _ = ws;
        var big = Path.Combine(root, "film.bin");
        var data = new byte[256 << 20];
        new Random(333).NextBytes(data);
        File.WriteAllBytes(big, data);
        var expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));
        var report = new StringBuilder($"256 MiB file, served by Backspace's WebDAV server on 127.0.0.1 ({DateTime.UtcNow:u})\n\n");
        await using var server = new LoopbackWebDavServer(new DirectorySnapshotTreeProvider(root));
        server.Start();
        using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(8));

        static (double First, double Whole, bool Same) Read(string path, string expected)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
            using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            var buffer = new byte[1 << 20];
            double first = -1;
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (first < 0) first = clock.Elapsed.TotalSeconds;
                hash.AppendData(buffer, 0, read);
            }
            return (first, clock.Elapsed.TotalSeconds, Convert.ToHexString(hash.GetHashAndReset()) == expected);
        }

        // macOS's WebDAV client, as Backspace mounts it.
        var dav = Path.Combine(ws.Root, "dav");
        Directory.CreateDirectory(dav);
        await UnixSnapshotMountRegistry.MountAsync(server, dav, "Probe", cancel.Token);
        try
        {
            var (first, whole, same) = Read(Path.Combine(dav, "film.bin"), expected);
            report.AppendLine($"WebDAV (mount_webdav, as you): first MiB after {first:F2} s, whole file {whole:F2} s ({256 / whole:F0} MiB/s), identical: {same}");
            Assert.True(same);
        }
        finally { UnixSnapshotMountRegistry.Unmount(dav); }

        // NFS: rclone serves the same WebDAV tree as NFS on 127.0.0.1.
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var start = new System.Diagnostics.ProcessStartInfo(Backspace.Services.AppPaths.RcloneBinary) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in new[] { "serve", "nfs", ":webdav:", "--webdav-url", server.Url, "--addr", "127.0.0.1:" + port, "--read-only",
                     "--vfs-cache-mode", "off", "--dir-cache-time", "1000h", "--config", "", "--log-level", "ERROR" })
            start.ArgumentList.Add(a);
        using var rclone = System.Diagnostics.Process.Start(start)!;
        var errors = rclone.StandardError.ReadToEndAsync();
        await Task.Delay(2000, cancel.Token);
        if (rclone.HasExited) report.AppendLine("NFS: rclone serve nfs exited: " + await errors);
        else
        {
            foreach (var asRoot in new[] { false, true })
            {
                var nfs = Path.Combine(ws.Root, asRoot ? "nfs-root" : "nfs");
                Directory.CreateDirectory(nfs);
                var options = $"port={port},mountport={port},tcp,vers=3,nolocks,rdonly,soft,timeo=600";
                var (code, output) = asRoot
                    ? UnixBackgroundService.Run("sudo", "-n", "/sbin/mount_nfs", "-o", options, "127.0.0.1:/", nfs)
                    : UnixBackgroundService.Run("/sbin/mount_nfs", "-o", options, "127.0.0.1:/", nfs);
                var who = asRoot ? "with root (sudo)" : "as you";
                if (code != 0) { report.AppendLine($"NFS (mount_nfs, {who}): could not mount ({code}): {output.Trim()}"); continue; }
                try
                {
                    var (first, whole, same) = Read(Path.Combine(nfs, "film.bin"), expected);
                    report.AppendLine($"NFS (mount_nfs, {who}): first MiB after {first:F2} s, whole file {whole:F2} s ({256 / whole:F0} MiB/s), identical: {same}");
                }
                finally { UnixBackgroundService.Run(asRoot ? "sudo" : "/sbin/umount", asRoot ? new[] { "-n", "/sbin/umount", "-f", nfs } : new[] { "-f", nfs }); }
            }
            rclone.Kill();
        }
        var text = report.ToString();
        var evidence = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "artifacts", "screenshots")).FullName;
        File.WriteAllText(Path.Combine(evidence, "u333-macos-mount-probe.txt"), text);
        TestContext.Current.SendDiagnosticMessage(text);
    }
}
