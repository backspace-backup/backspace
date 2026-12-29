using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Serilog;

namespace Backspace.Services.WebDav;

/// <summary>
/// A read-only WebDAV server on this computer only (127.0.0.1), serving a
/// <see cref="ISnapshotTreeProvider"/>: how a backup opens as a drive on
/// macOS and Linux (U333; owner, 7 December 2026: "Address ALL the gaps").
/// Windows shows the same tree through WinFsp; macOS mounts this with its
/// own WebDAV client and Linux through rclone (FUSE) or GNOME's gio, so no
/// driver has to be installed on a Mac.
///
/// The address carries a random secret (http://127.0.0.1:port/secret/):
/// another account on the computer can reach the port but not guess the
/// path. macOS shows a mount's address to every account (mount(8), ps(1)),
/// so there it also asks for a password, which only its client is given
/// (U438). Only OPTIONS, PROPFIND (depth 0 and 1), GET and HEAD (with byte
/// ranges) are answered; everything that would change something is refused
/// with 403, so the backup stays read-only whatever the client tries.
/// </summary>
public sealed class LoopbackWebDavServer : IAsyncDisposable
{
    private static ILogger _log => AppLogger.For<LoopbackWebDavServer>();

    private readonly ISnapshotTreeProvider _provider;
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly string _prefix;
    private Task? _loop;

    /// <param name="withPassword">Each request must also carry <see cref="Password"/>.</param>
    public LoopbackWebDavServer(ISnapshotTreeProvider provider, bool withPassword = false)
    {
        _provider = provider;
        if (withPassword)
        {
            Password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            _authorization = Encoding.UTF8.GetBytes("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(UserName + ":" + Password)));
        }
        Secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        Port = FreePort();
        _prefix = "/" + Secret + "/";
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}{_prefix}");
    }

    /// <summary>The requests being answered now, with when they began, in
    /// every server of this process: what a stuck mount was waiting for.</summary>
    internal static string[] InFlight() => _inFlight.Select(p => $"{p.Value.Started:HH:mm:ss.f} {p.Key.Item2} — {p.Value.Step}").OrderBy(s => s, StringComparer.Ordinal).ToArray();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(long, string), (DateTime Started, string Step)> _inFlight = new();
    private static long _requests;

    public int Port { get; }
    public string Secret { get; }
    internal const string UserName = "backspace";
    /// <summary>What the client must send, with <see cref="UserName"/>; null when the address is enough.</summary>
    internal string? Password { get; }
    private readonly byte[]? _authorization;
    /// <summary>http://127.0.0.1:port/secret/</summary>
    public string Url => $"http://127.0.0.1:{Port}{_prefix}";

    public void Start()
    {
        _listener.Start();
        _loop = Task.Run(() => LoopAsync(_stop.Token));
    }

    private static int FreePort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        var port = ((IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
        return port;
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync().ConfigureAwait(false); }
            catch (Exception) when (ct.IsCancellationRequested || !_listener.IsListening) { return; }
            catch (HttpListenerException ex) { _log.Warning(ex, "WebDAV server stopped accepting"); return; }
            _ = Task.Run(() => HandleAsync(context, ct), ct);
        }
    }

    private async Task HandleAsync(HttpListenerContext context, CancellationToken ct)
    {
        var response = context.Response;
        var key = (Interlocked.Increment(ref _requests), context.Request.HttpMethod + " " + context.Request.Url?.AbsolutePath);
        var started = DateTime.UtcNow;
        _inFlight[key] = (started, "received");
        MountTrace.Begin(step => { if (_inFlight.ContainsKey(key)) _inFlight[key] = (started, $"{step} ({DateTime.UtcNow:HH:mm:ss.f})"); });
        try
        {
            response.Headers["DAV"] = "1";
            response.Headers["MS-Author-Via"] = "DAV";
            var raw = context.Request.Url?.AbsolutePath ?? "/";
            if (!raw.StartsWith(_prefix.TrimEnd('/'), StringComparison.Ordinal)) { response.StatusCode = 404; return; }
            var relative = Uri.UnescapeDataString(raw[Math.Min(raw.Length, _prefix.Length - 1)..]).Trim('/');
            if (relative.Split('/').Any(part => part is ".." or ".")) { response.StatusCode = 400; return; }
            // A request's body (PROPFIND's XML) is read before answering: on
            // macOS and Linux .NET's own HTTP server leaves an unread body in
            // the connection, and the client's next request on it may never
            // be answered. A body over 1 MiB is no WebDAV a mount sends.
            if (context.Request.HasEntityBody)
            {
                var buffer = new byte[16384];
                long total = 0;
                int read;
                while ((read = await context.Request.InputStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    if ((total += read) > 1 << 20) { response.StatusCode = 413; return; }
            }
            if (_authorization is not null && !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(context.Request.Headers["Authorization"] ?? ""), _authorization))
            {
                response.Headers["WWW-Authenticate"] = "Basic realm=\"Backspace\"";
                response.StatusCode = 401;
                return;
            }
            switch (context.Request.HttpMethod)
            {
                case "OPTIONS":
                    response.Headers["Allow"] = "OPTIONS, PROPFIND, GET, HEAD";
                    response.StatusCode = 200;
                    break;
                case "PROPFIND":
                    await PropFindAsync(context, relative, ct).ConfigureAwait(false);
                    break;
                case "GET":
                case "HEAD":
                    await GetAsync(context, relative, ct).ConfigureAwait(false);
                    break;
                default:
                    // PUT, DELETE, MKCOL, MOVE, COPY, PROPPATCH, LOCK...: a backup is read-only.
                    response.StatusCode = 403;
                    break;
            }
        }
        catch (FileNotFoundException) { TrySet(response, 404); }
        catch (OperationCanceledException) { TrySet(response, 503); }
        catch (Exception ex) when (ex is ClientLeftException or HttpListenerException or ObjectDisposedException)
        {
            // The client went away mid-answer (Finder cancels reads it no longer needs).
            response.Abort();
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "WebDAV {Method} {Path} failed", context.Request.HttpMethod, context.Request.Url?.AbsolutePath);
            TrySet(response, 500);
        }
        finally
        {
            try { response.Close(); } catch (Exception) { }
            _inFlight.TryRemove(key, out _);
        }
    }

    private sealed class ClientLeftException(Exception inner) : Exception(inner.Message, inner);

    /// <summary>Writes to the client. Its failures are the client's leaving,
    /// told apart from those of the backup being read, which are IOExceptions too.</summary>
    private static async Task SendAsync(HttpListenerResponse response, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        try { await response.OutputStream.WriteAsync(bytes, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException) { throw new ClientLeftException(ex); }
    }

    private static void TrySet(HttpListenerResponse response, int status)
    {
        try { response.StatusCode = status; } catch (InvalidOperationException) { /* Headers already sent. */ }
    }

    private async Task PropFindAsync(HttpListenerContext context, string relative, CancellationToken ct)
    {
        var depth = context.Request.Headers["Depth"] ?? "1";
        var self = relative.Length == 0
            ? new WebDavEntry("", true, 0, DateTime.UtcNow)
            : await _provider.StatAsync(relative, ct).ConfigureAwait(false);
        if (self is null) { context.Response.StatusCode = 404; return; }
        var entries = new System.Collections.Generic.List<WebDavEntry> { self with { RelativePath = relative } };
        if (self.IsDirectory && depth != "0")
        {
            var children = await _provider.ListAsync(relative, ct).ConfigureAwait(false);
            if (children is not null) entries.AddRange(children);
        }
        var body = MultiStatus(entries);
        context.Response.StatusCode = 207;
        context.Response.ContentType = "application/xml; charset=utf-8";
        context.Response.ContentLength64 = body.Length;
        await SendAsync(context.Response, body, ct).ConfigureAwait(false);
    }

    /// <summary>The PROPFIND answer: one response per entry.</summary>
    internal byte[] MultiStatus(System.Collections.Generic.IEnumerable<WebDavEntry> entries)
    {
        using var stream = new MemoryStream();
        using (var xml = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false) }))
        {
            xml.WriteStartDocument();
            xml.WriteStartElement("D", "multistatus", "DAV:");
            foreach (var e in entries)
            {
                var name = e.RelativePath.Length == 0 ? "" : e.RelativePath.Split('/')[^1];
                xml.WriteStartElement("D", "response", "DAV:");
                xml.WriteElementString("D", "href", "DAV:", Href(e.RelativePath, e.IsDirectory));
                xml.WriteStartElement("D", "propstat", "DAV:");
                xml.WriteStartElement("D", "prop", "DAV:");
                xml.WriteElementString("D", "displayname", "DAV:", Displayed(name));
                xml.WriteStartElement("D", "resourcetype", "DAV:");
                if (e.IsDirectory) { xml.WriteStartElement("D", "collection", "DAV:"); xml.WriteEndElement(); }
                xml.WriteEndElement();
                if (!e.IsDirectory)
                {
                    xml.WriteElementString("D", "getcontentlength", "DAV:", e.SizeBytes.ToString(CultureInfo.InvariantCulture));
                    xml.WriteElementString("D", "getcontenttype", "DAV:", "application/octet-stream");
                    xml.WriteElementString("D", "getetag", "DAV:", $"\"{e.SizeBytes:x}-{e.LastWriteUtc.Ticks:x}\"");
                }
                var modified = DateTime.SpecifyKind(e.LastWriteUtc, DateTimeKind.Utc);
                xml.WriteElementString("D", "getlastmodified", "DAV:", modified.ToString("R", CultureInfo.InvariantCulture));
                xml.WriteElementString("D", "creationdate", "DAV:", modified.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
                xml.WriteEndElement(); // prop
                xml.WriteElementString("D", "status", "DAV:", "HTTP/1.1 200 OK");
                xml.WriteEndElement(); // propstat
                xml.WriteEndElement(); // response
            }
            xml.WriteEndElement();
            xml.WriteEndDocument();
        }
        return stream.ToArray();
    }

    /// <summary>Each path segment escaped; a folder ends with a slash.</summary>
    internal string Href(string relative, bool directory)
    {
        var escaped = string.Join("/", relative.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
        var href = _prefix + escaped;
        if (directory && !href.EndsWith('/')) href += "/";
        return href;
    }

    private async Task GetAsync(HttpListenerContext context, string relative, CancellationToken ct)
    {
        var response = context.Response;
        var entry = relative.Length == 0 ? null : await _provider.StatAsync(relative, ct).ConfigureAwait(false);
        if (entry is null) { response.StatusCode = relative.Length == 0 ? 405 : 404; return; }
        if (entry.IsDirectory) { response.StatusCode = 405; return; }
        response.ContentType = "application/octet-stream";
        response.Headers["Accept-Ranges"] = "bytes";
        response.Headers["Last-Modified"] = DateTime.SpecifyKind(entry.LastWriteUtc, DateTimeKind.Utc).ToString("R", CultureInfo.InvariantCulture);
        long start = 0, end = entry.SizeBytes - 1;
        var range = ParseRange(context.Request.Headers["Range"], entry.SizeBytes);
        if (range is { } asked) (start, end) = asked;
        else if (context.Request.Headers["Range"] is { Length: > 0 } && entry.SizeBytes > 0)
        {
            response.StatusCode = 416;
            response.Headers["Content-Range"] = $"bytes */{entry.SizeBytes}";
            return;
        }
        var length = Math.Max(0, end - start + 1);
        void Promise()
        {
            response.StatusCode = range is null ? 200 : 206;
            if (range is not null) response.Headers["Content-Range"] = $"bytes {start}-{end}/{entry.SizeBytes}";
            response.ContentLength64 = length;
        }
        if (context.Request.HttpMethod == "HEAD" || length == 0) { Promise(); return; }

        MountTrace.Note("opening");
        await using var source = await _provider.OpenAsync(relative, ct).ConfigureAwait(false);
        MountTrace.Note("opened; waiting for its first bytes");
        if (start > 0)
        {
            if (source.CanSeek) source.Seek(start, SeekOrigin.Begin);
            else await Skip(source, start, ct).ConfigureAwait(false);
        }
        // Its first bytes are read before anything is promised: a file that
        // can't be read is answered as an error.
        var buffer = new byte[81920];
        var left = length;
        var read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), ct).ConfigureAwait(false);
        if (read == 0) throw new EndOfStreamException("The file ended before its first byte.");
        Promise();
        try
        {
            while (true)
            {
                MountTrace.Note("sending");
                await SendAsync(response, buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                if ((left -= read) <= 0) return;
                read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), ct).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException($"The file ended {left} bytes early.");
            }
        }
        catch
        {
            // The rest was promised and never comes: closed normally, the
            // connection stayed open and the program reading the file waited
            // for it for ever (review, 29 December 2026, U463).
            response.Abort();
            throw;
        }
    }

    /// <summary>A name as XML can hold it: a control character, allowed in
    /// names on macOS and Linux, made the whole folder unlistable (U463).
    /// Clients open the file by its address, which keeps the real name.</summary>
    private static string Displayed(string name) => string.Concat(name.EnumerateRunes()
        .Select(r => r.IsBmp && !XmlConvert.IsXmlChar((char)r.Value) ? "\uFFFD" : r.ToString()));

    private static async Task Skip(Stream source, long count, CancellationToken ct)
    {
        var buffer = new byte[81920];
        while (count > 0)
        {
            var read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)), ct).ConfigureAwait(false);
            if (read == 0) return;
            count -= read;
        }
    }

    /// <summary>One range of "bytes=a-b", "bytes=a-" or "bytes=-n"; null
    /// when absent or unsatisfiable (several ranges are answered whole).</summary>
    internal static (long Start, long End)? ParseRange(string? header, long size)
    {
        if (string.IsNullOrEmpty(header) || !header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) || size <= 0) return null;
        var spec = header[6..].Trim();
        if (spec.Contains(',')) return null;
        var dash = spec.IndexOf('-');
        if (dash < 0) return null;
        var first = spec[..dash].Trim();
        var last = spec[(dash + 1)..].Trim();
        if (first.Length == 0)
        {
            if (!long.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out var suffix) || suffix <= 0) return null;
            return (Math.Max(0, size - suffix), size - 1);
        }
        if (!long.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var from) || from >= size) return null;
        if (last.Length == 0) return (from, size - 1);
        if (!long.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out var to) || to < from) return null;
        return (from, Math.Min(to, size - 1));
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try { _listener.Stop(); _listener.Close(); } catch (ObjectDisposedException) { }
        if (_loop is not null) { try { await _loop.ConfigureAwait(false); } catch (Exception) { } }
        _stop.Dispose();
    }
}
