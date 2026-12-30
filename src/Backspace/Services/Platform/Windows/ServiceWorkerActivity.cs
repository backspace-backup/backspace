using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;

namespace Backspace.Services.Platform.Windows;

/// <summary>At most two snapshots per second; never block the engine's stdout
/// handler on a desktop or write a progress file for every line.</summary>
internal sealed class ServiceWorkerActivity : IAsyncDisposable
{
    private readonly Stream _output;
    private readonly string _backupId;
    private readonly BackupProgressService _progress;
    private readonly BackupOrchestrator _orchestrator;
    private readonly IBackupEngine _engine;
    private readonly object _tailGate = new();
    private readonly System.Text.StringBuilder _tail = new();
    private long _tailEnd;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _pump;
    private string _queued = "";
    private RunRecord? _result;
    private int _dirty = 1;

    internal ServiceWorkerActivity(Stream output, string backupId, BackupProgressService progress, BackupOrchestrator orchestrator, IBackupEngine engine)
    {
        _output = output; _backupId = backupId; _progress = progress; _orchestrator = orchestrator; _engine = engine;
        progress.Updated += Updated; orchestrator.RunQueuedReasonChanged += Queued;
        orchestrator.RunEnded += Ended;
        engine.LineWritten += Line;
        _pump = PumpAsync();
    }
    private void Updated(string id) { if (id == _backupId) Interlocked.Exchange(ref _dirty, 1); }
    private void Queued(string id, string reason) { if (id == _backupId) { Volatile.Write(ref _queued, reason); Updated(id); } }
    private void Ended(string id, RunRecord record) { if (id == _backupId) { Volatile.Write(ref _result, record); Updated(id); } }
    private void Line(string line)
    {
        lock (_tailGate)
        {
            // Each line starts with when it was written (U176), shown in the
            // console's Timestamps column.
            var stamp = LogLineStamp.Prefix(DateTime.UtcNow);
            var kept = line.AsSpan(Math.Max(0, line.Length - ServiceActivity.TranscriptCharacters));
            _tailEnd += (long)stamp.Length + kept.Length + Environment.NewLine.Length;
            // Avoid first allocating a copy of a potentially huge line.
            _tail.Append(stamp).Append(kept).AppendLine();
            // Trim in batches so verbose output does not shift a full buffer
            // for every individual line after the first overflow.
            if (_tail.Length > ServiceActivity.TranscriptCharacters) _tail.Remove(0, _tail.Length - ServiceActivity.TranscriptCharacters / 2);
            if (_tail.Length > 0 && char.IsLowSurrogate(_tail[0])) _tail.Remove(0, 1);
        }
        Updated(_backupId);
    }
    private async Task WriteAsync(TimeSpan deadline)
    {
        var value = ServiceActivity.Capture(_backupId, _progress, Volatile.Read(ref _queued), Volatile.Read(ref _result));
        string tail; long end; lock (_tailGate) { tail = _tail.ToString(); end = _tailEnd; }
        _orchestrator.TryGetRunningRecord(_backupId, out var running);
        value = value with { TranscriptTail = tail, LogRunId = value.Result?.Id ?? running?.Id, TranscriptEnd = end,
            QueuedSeconds = _orchestrator.QueuedTime(_backupId).TotalSeconds };
        await BackupServicePipe.WriteMessageAsync(_output, ServiceActivity.Encode(value), deadline, CancellationToken.None).ConfigureAwait(false);
    }
    /// <summary>A report cut short can't be followed by another: the progress
    /// stops for the rest of the run. After 2 seconds of a busy computer it did,
    /// for hours (review, 30 December 2026, U463).</summary>
    internal static readonly TimeSpan SendLimit = TimeSpan.FromMinutes(1);

    private async Task PumpAsync()
    {
        var ticks = 0;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                if (Interlocked.Exchange(ref _dirty, 0) != 0 || ++ticks >= 20)
                { ticks = 0; await WriteAsync(SendLimit).ConfigureAwait(false); }
                await Task.Delay(500, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) { AppLogger.For<ServiceWorkerActivity>().Warning(ex, "Live progress could not be sent; backup history remains authoritative"); }
    }
    public async ValueTask DisposeAsync()
    {
        _progress.Updated -= Updated; _orchestrator.RunQueuedReasonChanged -= Queued; _orchestrator.RunEnded -= Ended;
        _engine.LineWritten -= Line;
        _stop.Cancel(); await _pump.ConfigureAwait(false);
        try { await WriteAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (Exception ex) { AppLogger.For<ServiceWorkerActivity>().Warning(ex, "The final live progress could not be sent"); }
        _stop.Dispose();
    }
}
