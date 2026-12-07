using System;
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
        await using var server = new LoopbackWebDavServer(new DirectorySnapshotTreeProvider(root));
        server.Start();
        var folder = Path.Combine(ws.Root, "mounted");
        Directory.CreateDirectory(folder);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var rclone = await UnixSnapshotMountRegistry.MountAsync(server.Url, folder, "Test backup", cancel.Token);
        try
        {
            Assert.True(UnixSnapshotMountRegistry.IsMountPoint(folder));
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
}
