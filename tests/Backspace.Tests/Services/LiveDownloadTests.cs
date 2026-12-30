using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U463: a download whose connection goes silent ends and says so; a
/// slow one that still moves goes on, and Cancel stays Cancel.</summary>
public sealed class LiveDownloadTests : IDisposable
{
    public LiveDownloadTests() => LiveDownload.Silence = TimeSpan.FromSeconds(2);
    public void Dispose() => LiveDownload.Silence = LiveDownload.DefaultSilence;

    /// <summary>A server on this computer that sends the headers and the
    /// pieces, with a pause before each, then nothing more.</summary>
    private sealed class SilentServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        public string Url { get; }
        public int Asked;

        public SilentServer(int length, int pieces, int pieceBytes, TimeSpan pause, bool headers = true)
        {
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
            _ = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    Interlocked.Increment(ref Asked);
                    _ = Task.Run(async () =>
                    {
                        using (client)
                        {
                            var stream = client.GetStream();
                            _ = await stream.ReadAsync(new byte[8192], _stop.Token);
                            if (headers) await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {length}\r\n\r\n"), _stop.Token);
                            for (var i = 0; headers && i < pieces; i++)
                            {
                                await Task.Delay(pause, _stop.Token);
                                await stream.WriteAsync(new byte[pieceBytes], _stop.Token);
                            }
                            await Task.Delay(Timeout.Infinite, _stop.Token);
                        }
                    });
                }
            });
        }

        public void Dispose() { _stop.Cancel(); _listener.Stop(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_update_whose_connection_goes_silent_ends_and_leaves_the_app_as_it_was(bool headers)
    {
        using var ws = new TempWorkspace();
        var root = ws.Sub("app");
        var exe = Path.Combine(root, "Backspace.exe");
        File.WriteAllText(exe, "old application");
        using var server = new SilentServer(1_000_000, 1, 1000, TimeSpan.Zero, headers);
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        var release = new WindowsUpdatePackage.Release(new Version(2, 0), "v2.0", "", "", server.Url + "/Backspace.exe", new string('0', 64), 1_000_000, Executable: true);
        var watch = Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<IOException>(() => WindowsUpdatePackage.DownloadAsync(http, release, exe, null, TestContext.Current.CancellationToken));
        Assert.Equal(LiveDownload.Silent, error.Message);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), $"It took {watch.Elapsed}.");
        Assert.Equal("old application", File.ReadAllText(exe));
        Assert.Empty(Directory.GetDirectories(WindowsUpdateRuntime.UpdatesFolder(root)));
    }

    [Fact]
    public async Task An_engine_whose_download_goes_silent_lets_the_next_backup_try_again()
    {
        using var ws = new TempWorkspace();
        using var server = new SilentServer(1_000_000, 1, 1000, TimeSpan.Zero);
        var before = Environment.GetEnvironmentVariable("BACKSPACE_ENGINE_SOURCE");
        Environment.SetEnvironmentVariable("BACKSPACE_ENGINE_SOURCE", server.Url);
        try
        {
            var manifest = new EngineInstallation.Manifest("0.0.0-test", new() { ["silent-engine.exe"] = new string('0', 64) });
            for (var i = 1; i <= 2; i++)
            {
                var error = await Assert.ThrowsAsync<EngineBinaryMissingException>(() =>
                    EngineInstallation.EnsureAsync(manifest, ws.Sub("engines"), null, TestContext.Current.CancellationToken));
                Assert.Contains(LiveDownload.Silent, error.Message);
                Assert.Equal(i, server.Asked);
            }
            Assert.Empty(Directory.GetFiles(ws.Sub("engines")));
        }
        finally { Environment.SetEnvironmentVariable("BACKSPACE_ENGINE_SOURCE", before); }
    }

    [Fact]
    public async Task A_slow_download_that_moves_goes_on_and_cancel_is_no_error()
    {
        // Longer in all than the limit on silence.
        using (var slow = new SilentServer(6000, 6, 1000, TimeSpan.FromMilliseconds(500)))
        {
            using var target = new MemoryStream();
            await CopyAsync(slow.Url, target, TestContext.Current.CancellationToken);
            Assert.Equal(6000, target.Length);
        }
        using var silent = new SilentServer(6000, 0, 0, TimeSpan.Zero);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CopyAsync(silent.Url, Stream.Null, cancel.Token));
    }

    private static async Task CopyAsync(string url, Stream target, CancellationToken ct)
    {
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await LiveDownload.SendAsync(http, request, ct);
        await using var body = await response.Content.ReadAsStreamAsync(ct);
        await LiveDownload.CopyAsync(body, target, ct);
    }
}
