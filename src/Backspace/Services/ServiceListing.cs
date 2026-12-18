using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;

namespace Backspace.Services;

/// <summary>
/// A revision's list of files, read by the background service for the window
/// (U405, owner, 17 December 2026: "Yes"). The service's backups have already
/// filled its engine cache with the revisions' folders, so it lists a revision
/// the window has not opened yet faster than the window can: measured on the
/// owner's Google Drive backup, 874,597 items in 32 s with a filled cache
/// against 87 s with an empty one.
///
/// <para>The window never shares the service's cache folder: the service
/// writing, as Windows' own account or root, in a folder the owner's account
/// can change would let any program running as the owner take over the
/// computer (a link planted in the cache). The service reads the revision
/// with its own cache and sends the list. It only reads: the request names a
/// backup, one of its sources, one of its destinations and a revision, which
/// the service checks against its own settings; no path to read or command is
/// accepted, and restic runs without a lock.</para>
///
/// <para>The answer comes in frames, each at most <see cref="MaximumFrameBytes"/>:
/// progress ("how many so far"), then the files, then an end frame saying how
/// many there were, or why there is no list. The window uses the list only
/// when the end frame counts what it received; otherwise it lists the
/// revision itself, as before.</para>
/// </summary>
internal static class ServiceListing
{
    /// <summary>Frames stay well under the service pipe's 1 MiB message limit.</summary>
    internal const int MaximumFrameBytes = 512 * 1024;

    /// <summary>The window lists through the service when this is set (the
    /// desktop, with a service); null in the service, its workers and tests.</summary>
    internal static Func<Request, IProgress<int>?, Action<IReadOnlyList<RevisionTreeNode>>?, CancellationToken, Task<IReadOnlyList<RevisionTreeNode>?>>? Route;

    internal sealed record Request(string BackupId, string SourcePath, string DestinationId, string StorageName, string SnapshotId)
    {
        /// <summary>The checks both sides make before anything is read.</summary>
        internal bool WellFormed =>
            Id(BackupId) && Id(DestinationId) && Id(StorageName)
            && SourcePath is { Length: > 0 and <= 4096 } && !SourcePath.Any(char.IsControl)
            && SnapshotId is { Length: 64 } && SnapshotId.All(char.IsAsciiHexDigitLower);

        private static bool Id(string? value) => value is { Length: > 0 and <= 200 } && !value.Any(char.IsControl);
    }

    /// <summary>One frame of the answer: progress, files, or the end.</summary>
    internal sealed record Frame(int? Listed = null, IReadOnlyList<RevisionTreeNode>? Nodes = null, bool End = false, int? Total = null, string? Error = null);

    // ───────────────────────── frames ─────────────────────────

    internal static byte[] Progress(int listed) => JsonSerializer.SerializeToUtf8Bytes(new { p = listed });

    internal static byte[] End(int total) => JsonSerializer.SerializeToUtf8Bytes(new { end = true, total });

    internal static byte[] Failed(string error) => JsonSerializer.SerializeToUtf8Bytes(new { end = true, error = error.Length > 2000 ? error[..2000] : error });

    /// <summary>The files in frames of at most <see cref="MaximumFrameBytes"/>.</summary>
    internal static IEnumerable<byte[]> Files(IReadOnlyList<RevisionTreeNode> nodes)
    {
        var buffer = new MemoryStream();
        var writer = new Utf8JsonWriter(buffer);
        var inFrame = 0;
        void Begin() { writer.WriteStartObject(); writer.WriteStartArray("n"); }
        byte[] Finish()
        {
            writer.WriteEndArray(); writer.WriteEndObject(); writer.Flush();
            var frame = buffer.ToArray();
            buffer.SetLength(0); writer.Reset(buffer); inFrame = 0;
            return frame;
        }
        Begin();
        foreach (var node in nodes)
        {
            writer.WriteStartArray();
            writer.WriteStringValue(node.Path);
            writer.WriteNumberValue(node.IsDirectory ? 1 : 0);
            writer.WriteNumberValue(node.SizeBytes);
            writer.WriteNumberValue(node.ModifiedUtc.Ticks);
            if (node.Special is not null) writer.WriteStringValue(node.Special);
            writer.WriteEndArray();
            inFrame++;
            writer.Flush();
            // A path is at most a few thousand bytes: room is left for the next.
            if (buffer.Length > MaximumFrameBytes - 64 * 1024)
            {
                yield return Finish();
                Begin();
            }
        }
        if (inFrame > 0) yield return Finish();
        writer.Dispose();
    }

    internal static Frame Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is 0 or > MaximumFrameBytes) throw new InvalidDataException("Invalid listing frame.");
        using var document = JsonDocument.Parse(bytes.ToArray());
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid listing frame.");
        if (root.TryGetProperty("p", out var progress)) return new(Listed: progress.GetInt32());
        if (root.TryGetProperty("end", out var end) && end.ValueKind == JsonValueKind.True)
            return root.TryGetProperty("error", out var error) ? new(End: true, Error: error.GetString() ?? "")
                : new(End: true, Total: root.GetProperty("total").GetInt32());
        if (!root.TryGetProperty("n", out var array) || array.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Invalid listing frame.");
        var nodes = new List<RevisionTreeNode>(array.GetArrayLength());
        foreach (var item in array.EnumerateArray())
        {
            var length = item.GetArrayLength();
            if (length is < 4 or > 5) throw new InvalidDataException("Invalid listing entry.");
            var ticks = item[3].GetInt64();
            if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks) throw new InvalidDataException("Invalid listing date.");
            nodes.Add(new RevisionTreeNode(item[0].GetString() ?? throw new InvalidDataException("Invalid listing entry."),
                item[1].GetInt32() == 1, item[2].GetInt64(), new DateTime(ticks, DateTimeKind.Utc), length == 5 ? item[4].GetString() : null));
        }
        return new(Nodes: nodes);
    }

    /// <summary>The window's side: reads frames until the end and returns the
    /// list when it is whole; null when the service had none (the caller then
    /// lists the revision itself).</summary>
    internal static async Task<IReadOnlyList<RevisionTreeNode>?> ReceiveAsync(Func<CancellationToken, Task<byte[]>> next,
        IProgress<int>? progress, Action<IReadOnlyList<RevisionTreeNode>>? onNodes, CancellationToken ct)
    {
        var all = new List<RevisionTreeNode>();
        while (true)
        {
            var frame = Parse(await next(ct).ConfigureAwait(false));
            if (frame.Listed is { } listed) progress?.Report(listed);
            else if (frame.Nodes is { } nodes)
            {
                all.AddRange(nodes);
                progress?.Report(all.Count);
            }
            else if (frame.End)
            {
                if (frame.Error is { } error)
                {
                    AppLogger.For(nameof(ServiceListing)).Information("The background service did not list the revision: {Reason}", error);
                    return null;
                }
                // Only a list the service counted the same way is used, and only
                // then shown: a partial one would be shown twice once the
                // window lists the revision itself.
                if (frame.Total != all.Count) return null;
                onNodes?.Invoke(all);
                return all;
            }
        }
    }

    // ───────────────────────── the service's side ─────────────────────────

    /// <summary>Lists the revision with this process's engine and settings and
    /// sends the frames. Never throws for a refusal or a failed listing: the
    /// window is told why in the end frame.</summary>
    internal static async Task ServeAsync(Request request, AppConfig config, IBackupEngine engine,
        Func<byte[], CancellationToken, Task> send, CancellationToken ct)
    {
        byte[] answer;
        var lastSent = DateTime.MinValue;
        var sending = new object();
        var listed = false;
        try
        {
            if (!request.WellFormed) throw new InvalidDataException("The request is not well formed.");
            var backup = config.Backups.SingleOrDefault(b => b.Id == request.BackupId)
                ?? throw new InvalidDataException("This backup is not in the background service's settings.");
            var source = backup.SourcePaths.SingleOrDefault(s => s == request.SourcePath)
                ?? throw new InvalidDataException("This folder is not one of the backup's sources.");
            var target = backup.Targets.SingleOrDefault(t => t.DestinationId == request.DestinationId && t.StorageName == request.StorageName)
                ?? throw new InvalidDataException("This destination is not one of the backup's.");
            var destination = config.Destinations.SingleOrDefault(d => d.Id == target.DestinationId)
                ?? throw new InvalidDataException("This destination is not in the background service's settings.");
            var progress = new InlineProgress(count =>
            {
                // At most four a second, one at a time (several listings report
                // at once); the window only shows a count.
                lock (sending)
                {
                    if (listed || DateTime.UtcNow - lastSent < TimeSpan.FromMilliseconds(250)) return;
                    lastSent = DateTime.UtcNow;
                    try { send(Progress(count), ct).GetAwaiter().GetResult(); } catch (Exception) { /* the end frame tells */ }
                }
            });
            var nodes = await engine.ListSnapshotTreeAsync(backup, source, destination, target.StorageName, 1, ct,
                expectedSnapshotId: request.SnapshotId, progress: progress).ConfigureAwait(false);
            // No progress frame may come between the files.
            lock (sending) listed = true;
            if (nodes is null) answer = Failed("The revision could not be listed completely.");
            else
            {
                foreach (var frame in Files(nodes)) await send(frame, ct).ConfigureAwait(false);
                answer = End(nodes.Count);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            lock (sending) listed = true;
            answer = Failed(ex.Message);
        }
        await send(answer, ct).ConfigureAwait(false);
    }

    /// <summary>Reports on the calling thread, so frames go out in order.</summary>
    private sealed class InlineProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }
}
