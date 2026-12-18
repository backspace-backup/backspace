using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services.Platform.Windows;

namespace Backspace.Services;

/// <summary>The Windows service's activity, asked over its pipe.</summary>
internal static partial class ServiceActivity
{
    internal static async Task<Snapshot> ReadAsync(ServiceWorkerBinding binding, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        using var pipe = await BackupServicePipe.ConnectAsync(binding.ServiceName + "-runs", binding.ServiceSid, TimeSpan.FromSeconds(2), deadline.Token).ConfigureAwait(false);
        await BackupServicePipe.WriteMessageAsync(pipe, Encode(new ServiceHostRequest(1, "activity")), TimeSpan.FromSeconds(2), deadline.Token).ConfigureAwait(false);
        return Parse(await BackupServicePipe.ReadResponseAsync(pipe, TimeSpan.FromSeconds(2), deadline.Token).ConfigureAwait(false));
    }

    /// <summary>The activity once it differs from <paramref name="known"/>
    /// (U224): the service answers when something changes, never on a timer;
    /// with <paramref name="stateOnly"/>, when a run starts, stops or ends.
    /// The service stopping breaks the connection, which ends the wait.</summary>
    internal static async Task<Snapshot> WaitAsync(ServiceWorkerBinding binding, long known, bool stateOnly, CancellationToken token)
    {
        using var pipe = await BackupServicePipe.ConnectAsync(binding.ServiceName + "-runs", binding.ServiceSid, TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
        await BackupServicePipe.WriteMessageAsync(pipe, Encode(new ServiceHostRequest(1, stateOnly ? "state-wait" : "activity-wait",
                Revision: known.ToString(System.Globalization.CultureInfo.InvariantCulture))), TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
        return Parse(await BackupServicePipe.ReadResponseAsync(pipe, Timeout.InfiniteTimeSpan, token).ConfigureAwait(false));
    }

    /// <summary>A revision's files, listed by the service with its filled
    /// cache (U405); null when it could not.</summary>
    internal static async Task<System.Collections.Generic.IReadOnlyList<RevisionTreeNode>?> ListAsync(ServiceWorkerBinding binding,
        ServiceListing.Request request, IProgress<int>? progress, Action<System.Collections.Generic.IReadOnlyList<RevisionTreeNode>>? onNodes,
        CancellationToken token)
    {
        using var pipe = await BackupServicePipe.ConnectAsync(binding.ServiceName + "-runs", binding.ServiceSid, TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
        await BackupServicePipe.WriteMessageAsync(pipe, Encode(new ServiceHostRequest(1, "list", BackupId: request.BackupId, Path: request.SourcePath,
            Destination: request.DestinationId, Storage: request.StorageName, Snapshot: request.SnapshotId)), TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        // The last frame waits for its receipt (SendResponseAsync).
        var ended = false;
        var listed = await ServiceListing.ReceiveAsync(async t =>
        {
            var frame = await BackupServicePipe.ReadMessageAsync(pipe, Timeout.InfiniteTimeSpan, t).ConfigureAwait(false);
            ended = frame.AsSpan().StartsWith("{\"end\":true"u8);
            return frame;
        }, progress, onNodes, token).ConfigureAwait(false);
        if (ended)
        {
            await pipe.WriteAsync(new byte[] { 6 }, token).ConfigureAwait(false);
            await pipe.FlushAsync(token).ConfigureAwait(false);
        }
        return listed;
    }

    internal static async Task CancelAsync(ServiceWorkerBinding binding, string runId, CancellationToken token)
    {
        if (!Guid.TryParseExact(runId, "N", out _)) throw new ArgumentException("Invalid run identity.");
        // A Stop waits its turn instead of giving up after 3 seconds (U224).
        using var pipe = await BackupServicePipe.ConnectAsync(binding.ServiceName + "-runs", binding.ServiceSid, TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
        await BackupServicePipe.WriteMessageAsync(pipe, Encode(new ServiceHostRequest(1, "cancel", RunId: runId)), TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        var reply = JsonSerializer.Deserialize<ServiceScheduledRun.Response>(await BackupServicePipe.ReadResponseAsync(pipe, TimeSpan.FromSeconds(15), token).ConfigureAwait(false), ServiceRunAuthorization.Tolerant);
        if (reply is null || reply.Version != 1 || reply.Error is not (null or "not-running"))
            throw new IOException("The background backup has not confirmed the stop request.");
    }
}
