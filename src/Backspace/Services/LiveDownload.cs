using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Backspace.Services;

/// <summary>Downloads that end when the connection goes silent (U463).
/// HttpClient's timeout stops counting once the headers have arrived: a
/// computer put to sleep or moved to another network left an update at
/// "Downloading" for good, and every backup waiting for its engine. There is
/// no limit on the whole download: a slow one that moves goes on.</summary>
internal static class LiveDownload
{
    /// <summary>How long nothing at all may arrive.</summary>
    internal static readonly TimeSpan DefaultSilence = TimeSpan.FromMinutes(2);
    /// <summary>Shortened by tests.</summary>
    internal static TimeSpan Silence = DefaultSilence;
    internal const string Silent = "The download stopped responding.";

    /// <summary>Sends a request; returns once the headers are there.</summary>
    internal static Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage request, CancellationToken ct) =>
        WithinAsync(token => http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token), ct);

    internal static Task<int> ReadAsync(Stream body, Memory<byte> buffer, CancellationToken ct) =>
        WithinAsync(token => body.ReadAsync(buffer, token).AsTask(), ct);

    internal static async Task CopyAsync(Stream body, Stream target, CancellationToken ct)
    {
        var buffer = new byte[81920];
        int read;
        while ((read = await ReadAsync(body, buffer, ct).ConfigureAwait(false)) > 0)
            await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
    }

    private static async Task<T> WithinAsync<T>(Func<CancellationToken, Task<T>> step, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Silence);
        try { return await step(limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested) { throw new IOException(Silent, ex); }
    }
}
