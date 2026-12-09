using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Backspace.Services.WebDav;
using Serilog;

namespace Backspace.Services.Fuse;

/// <summary>
/// A mounted backup's file system on macOS and Linux (U333), the counterpart
/// of <see cref="WinFsp.WinFspSnapshotFs"/>: the same tree
/// (<see cref="ISnapshotTreeProvider"/>: folders answered from memory, a file
/// fetched when first read and readable while it downloads), answered to
/// FUSE by path. Read-only: anything that would write is refused.
///
/// These methods take and return managed values; <see cref="FuseMount"/>
/// turns FUSE's calls into them. Each returns 0 or a byte count, or a
/// negative errno, as libfuse expects.
/// </summary>
internal sealed class FuseSnapshotFs : IDisposable
{
    private static ILogger _log => AppLogger.For<FuseSnapshotFs>();

    // errno values shared by Linux and macOS.
    internal const int ENOENT = 2, EINTR = 4, EIO = 5, EBADF = 9, EACCES = 13, EISDIR = 21, EINVAL = 22, EROFS = 30;
    private const int O_ACCMODE = 3, W_OK = 2;

    private readonly ISnapshotTreeProvider _provider;
    private readonly CancellationTokenSource _stopping = new();
    private readonly ConcurrentDictionary<ulong, Handle> _handles = new();
    private long _nextHandle;

    public FuseSnapshotFs(ISnapshotTreeProvider provider) => _provider = provider;

    /// <summary>Open files, for tests.</summary>
    internal int OpenCount => _handles.Count;

    /// <summary>An entry's name in its folder.</summary>
    internal static string Leaf(WebDavEntry entry)
    {
        var slash = entry.RelativePath.LastIndexOf('/');
        return slash >= 0 ? entry.RelativePath[(slash + 1)..] : entry.RelativePath;
    }

    /// <summary>FUSE's path ("/a/b") as the provider's ("a/b").</summary>
    internal static string Relative(string path) => path.Trim('/');

    public int GetAttr(string path, out WebDavEntry? entry)
    {
        entry = Stat(path);
        return entry is null ? -ENOENT : 0;
    }

    public int Access(string path, int mask)
    {
        if (Stat(path) is null) return -ENOENT;
        return (mask & W_OK) != 0 ? -EROFS : 0;
    }

    public int Open(string path, int flags, out ulong handle)
    {
        handle = 0;
        if ((flags & O_ACCMODE) != 0) return -EROFS;
        var entry = Stat(path);
        if (entry is null) return -ENOENT;
        if (entry.IsDirectory) return -EISDIR;
        handle = (ulong)Interlocked.Increment(ref _nextHandle);
        _handles[handle] = new Handle(entry);
        return 0;
    }

    /// <summary>Reads into <paramref name="destination"/>: the whole range
    /// asked, or up to the end of the file (FUSE takes a shorter answer as
    /// the end). A file still downloading answers once that range has
    /// arrived; this thread waits for it, as FUSE has threads to spare.</summary>
    public int Read(ulong handle, Span<byte> destination, long offset)
    {
        if (!_handles.TryGetValue(handle, out var file)) return -EBADF;
        var size = file.Entry.SizeBytes;
        if (offset < 0) return -EINVAL;
        if (offset >= size || destination.Length == 0) return 0;
        var wanted = (int)Math.Min(destination.Length, size - offset);
        try
        {
            var stream = file.EnsureStream(_provider);
            if (stream is ProgressiveFileStream progressive)
            {
                if (progressive.File.TryRead(offset, destination[..wanted], out var ready)) return ready;
                var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(wanted);
                try
                {
                    var arrived = progressive.File.ReadAsync(offset, buffer.AsMemory(0, wanted), _stopping.Token).AsTask().GetAwaiter().GetResult();
                    buffer.AsSpan(0, arrived).CopyTo(destination);
                    return arrived;
                }
                finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
            }
            return file.ReadAt(offset, destination[..wanted]);
        }
        catch (OperationCanceledException) { return -EINTR; }
        catch (FileNotFoundException ex)
        {
            _log.Warning(ex, "Read failed for {Path}: file vanished from snapshot", file.Entry.RelativePath);
            return -ENOENT;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Read failed for {Path}", file.Entry.RelativePath);
            return -EIO;
        }
    }

    public int Release(ulong handle)
    {
        if (_handles.TryRemove(handle, out var file)) file.Dispose();
        return 0;
    }

    /// <summary>A folder's entries, or an errno.</summary>
    public int ReadDir(string path, out IReadOnlyList<WebDavEntry> children)
    {
        children = Array.Empty<WebDavEntry>();
        var entry = Stat(path);
        if (entry is null) return -ENOENT;
        if (!entry.IsDirectory) return -20; // ENOTDIR on Linux and macOS
        try
        {
            children = _provider.ListAsync(Relative(path), _stopping.Token).GetAwaiter().GetResult() ?? Array.Empty<WebDavEntry>();
            return 0;
        }
        catch (OperationCanceledException) { return -EINTR; }
        catch (Exception ex)
        {
            _log.Warning(ex, "Listing {Path} failed", path);
            return -EIO;
        }
    }

    private WebDavEntry? Stat(string path)
    {
        try { return _provider.StatAsync(Relative(path), _stopping.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            _log.Warning(ex, "Stat failed for {Path}", path);
            return null;
        }
    }

    /// <summary>Unmounting: reads still waiting for a download answer at
    /// once, so FUSE's threads can finish.</summary>
    public void Stop()
    {
        try { _stopping.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        Stop();
        foreach (var key in _handles.Keys) Release(key);
    }

    private sealed class Handle(WebDavEntry entry) : IDisposable
    {
        public WebDavEntry Entry { get; } = entry;
        private readonly object _gate = new();
        private Stream? _stream;

        public Stream EnsureStream(ISnapshotTreeProvider provider)
        {
            lock (_gate)
            {
                if (_stream is null)
                {
                    var stream = provider.OpenAsync(Entry.RelativePath, CancellationToken.None).GetAwaiter().GetResult();
                    if (!stream.CanSeek)
                    {
                        stream.Dispose();
                        throw new InvalidOperationException("The snapshot provider returned a stream that can't seek.");
                    }
                    _stream = stream;
                }
                return _stream;
            }
        }

        /// <summary>FUSE may read one open file from several threads: the
        /// position and the read share the lock.</summary>
        public int ReadAt(long offset, Span<byte> destination)
        {
            lock (_gate)
            {
                var stream = _stream!;
                stream.Position = offset;
                var total = 0;
                while (total < destination.Length)
                {
                    var n = stream.Read(destination[total..]);
                    if (n <= 0) break;
                    total += n;
                }
                return total;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                try { _stream?.Dispose(); } catch (Exception) { }
                _stream = null;
            }
        }
    }
}
