using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;

namespace Backspace.Services.Platform.Unix;

/// <summary>
/// The macOS and Linux background service's activity, for the window (U332;
/// owner, 7 December 2026: "This is not feature parity! Please be more
/// thorough!"). As with the Windows service, a run it does shows on its card
/// with its progress and Stop, in Activity &amp; logs with its live output,
/// and Run now goes through it. The service answers on a socket beside the
/// snapshot helper's, in the folder only its owner can open
/// (<see cref="UnixFileSnapshots.RunDirectory"/>), one JSON line each way.
/// Purely event based, as on Windows (U224): a waiting request is answered
/// when something changes.
/// </summary>
internal static class UnixServiceActivity
{
    internal static string SocketPath(string executable)
        => Path.Combine(Path.GetDirectoryName(UnixFileSnapshots.SocketPath(executable))!, "service.sock");

    /// <summary>This copy, as its service knows it; tests point it at theirs.</summary>
    internal static string? Program = Environment.ProcessPath;

    internal sealed record Request(string Command, long Known = 0, bool StateOnly = false, string? RunId = null,
        string? BackupId = null, string? Operation = null, bool WaiveBattery = false, bool WaiveMetered = false, string[]? OnlyTargets = null,
        string? BackupName = null, string? SourcePath = null, string? DestinationId = null, string? StorageName = null, string? SnapshotId = null);

    internal sealed record Reply(string? Error = null, string? RunId = null, string[][]? Backups = null);

    /// <summary>Whether this copy's service is listening.</summary>
    internal static bool Reachable(string? executable = null)
        => (executable ?? Program) is { Length: > 0 } program && !OperatingSystem.IsWindows() && File.Exists(SocketPath(program));

    // ───────────────────────── the window's side ─────────────────────────

    /// <summary>The window's monitor; null in the service itself.</summary>
    internal static BackgroundServiceActivity? ForDesktop()
    {
        if (UnixBackgroundService.IsHost || string.IsNullOrEmpty(Program)) return null;
        var monitor = new BackgroundServiceActivity(
            async token => Reachable() ? await ReadAsync(token).ConfigureAwait(false) : null,
            CancelAsync,
            async (known, stateOnly, token) => Reachable() ? await WaitAsync(known, stateOnly, token).ConfigureAwait(false) : null);
        // The service makes its socket when it starts (U394).
        var socket = SocketPath(Program);
        monitor.WakeOnFile(Path.GetDirectoryName(socket)!, Path.GetFileName(socket));
        return monitor;
    }

    internal static async Task<ServiceActivity.Snapshot> ReadAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        return ServiceActivity.Parse(await AskAsync(new Request("activity"), deadline.Token).ConfigureAwait(false));
    }

    internal static async Task<ServiceActivity.Snapshot> WaitAsync(long known, bool stateOnly, CancellationToken token)
        => ServiceActivity.Parse(await AskAsync(new Request(stateOnly ? "state-wait" : "activity-wait", Known: known), token).ConfigureAwait(false));

    internal static async Task CancelAsync(string runId, CancellationToken token)
    {
        if (!Guid.TryParseExact(runId, "N", out _)) throw new ArgumentException("Invalid run identity.");
        var reply = JsonSerializer.Deserialize<Reply>(await AskAsync(new Request("cancel", RunId: runId), token).ConfigureAwait(false), ServiceJson.Tolerant);
        if (reply is null || reply.Error is not (null or "not-running"))
            throw new IOException("The background backup has not confirmed the stop request.");
    }

    /// <summary>Asks the service to run this backup (Run now, U332): it reads
    /// every file, as scheduled runs do. Null when it started; otherwise why not.</summary>
    internal static async Task<string?> StartAsync(string backupId, WaivedConditions waived, IReadOnlyList<string>? onlyTargets, CancellationToken token, string operation = "backup")
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var reply = JsonSerializer.Deserialize<Reply>(await AskAsync(new Request("start", BackupId: backupId, Operation: operation,
            WaiveBattery: waived.Battery, WaiveMetered: waived.Metered, OnlyTargets: onlyTargets?.ToArray()), deadline.Token).ConfigureAwait(false), ServiceJson.Tolerant)
            ?? throw new IOException("The background service didn't answer.");
        return reply.Error;
    }

    /// <summary>The command line's --run, --check and --prune through the
    /// service, as on Windows: it reads every file, and the window shows the
    /// run. Prints the run's output as it comes; 0 when each succeeded, 2
    /// when there was nothing to run, 4 otherwise.</summary>
    internal static async Task<int> RunFromCommandLineAsync(string? name, string operation, TextWriter output, CancellationToken cancellation)
    {
        var listed = JsonSerializer.Deserialize<Reply>(await AskAsync(new Request("select", BackupName: name, Operation: operation), cancellation).ConfigureAwait(false), ServiceJson.Tolerant)
            ?? throw new IOException("The background service didn't answer.");
        if (listed.Error is not null) throw new IOException(listed.Error);
        if (listed.Backups is not { Length: > 0 } backups)
        {
            await output.WriteLineAsync(name is null ? "No enabled backups." : $"No backup named '{name}' found.").ConfigureAwait(false);
            return 2;
        }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += cancel;
        var code = 0;
        try
        {
            foreach (var pair in backups)
            {
                var (id, title) = (pair[0], pair[1]);
                await output.WriteLineAsync($"=== {title} :: {operation} ===").ConfigureAwait(false);
                var before = await ReadAsync(stop.Token).ConfigureAwait(false);
                var refused = await StartAsync(id, default, null, stop.Token, operation).ConfigureAwait(false);
                if (refused is not null)
                {
                    await output.WriteLineAsync(refused == "busy" ? "Already running in the background service." : "Nothing was started: " + refused).ConfigureAwait(false);
                    code = 4;
                    continue;
                }
                var previous = ServiceActivity.ForBackup(before, id)?.RunId;
                var activity = await ReadAsync(stop.Token).ConfigureAwait(false);
                string? runId = null;
                long printed = 0;
                while (true)
                {
                    var mine = ServiceActivity.ForBackup(activity, id);
                    if (mine?.BackupId == id && mine.RunId != previous) runId ??= mine.RunId;
                    if (runId is not null && mine?.RunId == runId && mine.Progress is { } progress)
                    {
                        // New output since the last look.
                        var tail = progress.TranscriptTail;
                        var fresh = (int)Math.Clamp(progress.TranscriptEnd - printed, 0, tail.Length);
                        if (fresh > 0) await output.WriteAsync(tail[^fresh..]).ConfigureAwait(false);
                        printed = progress.TranscriptEnd;
                    }
                    var going = mine?.RunId == runId && ServiceRunPhases.IsGoing(mine?.State);
                    if (runId is not null && !going)
                    {
                        var result = mine?.Progress?.Result;
                        await output.WriteLineAsync(result?.Summary ?? "The run ended; see Activity & logs for its outcome.").ConfigureAwait(false);
                        code = Math.Max(code, result is null ? 4 : ServiceRunPhases.CommandLineCode(result));
                        break;
                    }
                    try { activity = await WaitAsync(activity.Sequence, stateOnly: false, stop.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested && runId is not null)
                    {
                        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                        await CancelAsync(runId, limit.Token).ConfigureAwait(false);
                        throw;
                    }
                }
            }
            return code;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        { await output.WriteLineAsync("Cancellation requested. Check Activity & logs for the final outcome.").ConfigureAwait(false); return 1; }
        // Lost after a backup started there: not run again here.
        catch (NotReachedException ex) { throw new IOException(ex.Message, ex); }
        finally { Console.CancelKeyPress -= cancel; }
    }

    /// <summary>Whether the service runs anything now (Quit and updates ask).</summary>
    internal static bool AnyRunning()
    {
        if (!Reachable()) return false;
        try { return ServiceActivity.AnyRunning(Task.Run(() => ReadAsync(CancellationToken.None)).GetAwaiter().GetResult()); }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or InvalidDataException or JsonException) { return false; }
    }

    /// <summary>The service's socket is there but nothing answers it (the
    /// service stopped or crashed): nothing reached it, so this process can
    /// run the work itself.</summary>
    internal sealed class NotReachedException(string message, Exception inner) : IOException(message, inner);

    private static async Task<byte[]> AskAsync(Request request, CancellationToken token)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try { await socket.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath(Program!)), token).ConfigureAwait(false); }
        catch (SocketException ex) { throw new NotReachedException("The background service isn't running: " + ex.Message, ex); }
        try
        {
            await socket.SendAsync(Line(JsonSerializer.SerializeToUtf8Bytes(request, ServiceJson.Strict)), SocketFlags.None, token).ConfigureAwait(false);
            return await ReadLineAsync(socket, token).ConfigureAwait(false) ?? throw new IOException("The background service closed the connection without answering.");
        }
        catch (SocketException ex) { throw new IOException("The background service couldn't be reached: " + ex.Message, ex); }
    }

    /// <summary>A revision's files, listed by the service with its filled
    /// cache (U405); null when it is not running or could not.</summary>
    internal static async Task<IReadOnlyList<RevisionTreeNode>?> ListAsync(ServiceListing.Request request, IProgress<int>? progress,
        Action<IReadOnlyList<RevisionTreeNode>>? onNodes, CancellationToken token)
    {
        if (!Reachable()) return null;
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try { await socket.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath(Program!)), token).ConfigureAwait(false); }
        catch (SocketException) { return null; }
        await socket.SendAsync(Line(JsonSerializer.SerializeToUtf8Bytes(new Request("list", BackupId: request.BackupId, SourcePath: request.SourcePath,
            DestinationId: request.DestinationId, StorageName: request.StorageName, SnapshotId: request.SnapshotId), ServiceJson.Strict)), SocketFlags.None, token).ConfigureAwait(false);
        using var stream = new NetworkStream(socket, ownsSocket: false);
        var lines = new LineReader(stream, ServiceListing.MaximumFrameBytes);
        return await ServiceListing.ReceiveAsync(async t => await lines.NextAsync(t).ConfigureAwait(false)
            ?? throw new IOException("The background service closed the connection before the end of the list."), progress, onNodes, token).ConfigureAwait(false);
    }

    /// <summary>Lines one after another, keeping what came after each.</summary>
    internal sealed class LineReader(Stream stream, int limit)
    {
        private readonly byte[] _chunk = new byte[65536];
        private int _start, _end;

        internal async Task<byte[]?> NextAsync(CancellationToken token)
        {
            var line = new List<byte>();
            while (true)
            {
                var newline = Array.IndexOf(_chunk, (byte)'\n', _start, _end - _start);
                if (newline >= 0)
                {
                    line.AddRange(new ArraySegment<byte>(_chunk, _start, newline - _start));
                    _start = newline + 1;
                    return line.ToArray();
                }
                line.AddRange(new ArraySegment<byte>(_chunk, _start, _end - _start));
                if (line.Count > limit) throw new InvalidDataException("The background service's answer is too large.");
                _start = 0;
                _end = await stream.ReadAsync(_chunk, token).ConfigureAwait(false);
                if (_end == 0) return line.Count > 0 ? line.ToArray() : null;
            }
        }
    }

    private static byte[] Line(byte[] json) => [.. json, (byte)'\n'];

    private static async Task<byte[]?> ReadLineAsync(Socket socket, CancellationToken token)
    {
        var buffer = new List<byte>();
        var chunk = new byte[16384];
        while (true)
        {
            var read = await socket.ReceiveAsync(chunk, SocketFlags.None, token).ConfigureAwait(false);
            if (read == 0) return buffer.Count > 0 ? buffer.ToArray() : null;
            for (var i = 0; i < read; i++)
            {
                if (chunk[i] == (byte)'\n') { buffer.AddRange(chunk.AsSpan(0, i).ToArray()); return buffer.ToArray(); }
            }
            buffer.AddRange(chunk.AsSpan(0, read).ToArray());
            if (buffer.Count > ServiceActivity.MaximumBytes) throw new InvalidDataException("The background service's answer is too large.");
        }
    }

    // ───────────────────────── the service's side ─────────────────────────

    /// <summary>The service's activity and its socket, in the service host.</summary>
    internal sealed class Server : IDisposable
    {
        private sealed class Run
        {
            public required string RunId;
            public required string BackupId;
            public required string Operation;
            public required DateTime StartedUtc;
            /// <summary>Where the run is (U431): the host learns of a run once
            /// it runs; moved only by <see cref="Move"/>, under the server's lock.</summary>
            public ServiceRunPhase Phase { get; private set; } = ServiceRunPhase.Running;
            public string State => ServiceRunPhases.Name(Phase);

            /// <summary>Moves the run, unless its lifecycle forbids it (an
            /// ended run ending again): that move is refused and logged.</summary>
            public bool Move(ServiceRunPhase next)
            {
                if (ServiceRunPhases.Refusal(Phase, next) is { } refused)
                {
                    AppLogger.For<Server>().Warning("Run {RunId} of {BackupId} was not moved: {Refusal}", RunId, BackupId, refused);
                    return false;
                }
                Phase = next;
                return true;
            }
            public string Queued = "";
            /// <summary>Listed by <see cref="Progressed"/> for as long as the
            /// orchestrator says a check or cleanup of the backup goes on.</summary>
            public bool FromActivity;
            public RunRecord? Result;
            public readonly StringBuilder Tail = new();
            public long TailEnd;
        }

        private readonly string _executable;
        private readonly BackupOrchestrator _orchestrator;
        private readonly BackupProgressService _progress;
        private readonly IBackupEngine _engine;
        private readonly LogStore _logs;
        private readonly ConfigStore _config;
        private readonly object _gate = new();
        private readonly Dictionary<string, Run> _running = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Run> _finished = new(StringComparer.Ordinal);
        private Run? _last;
        private long _sequence, _stateSequence;
        private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _stop = new();
        private Socket? _listener;
        private readonly Task _serving;
        private readonly Timer _relief;
        private int _reliefDue = 1;

        internal Server(string executable, BackupOrchestrator orchestrator, BackupProgressService progress, IBackupEngine engine, LogStore logs, ConfigStore config)
        {
            _executable = executable; _orchestrator = orchestrator; _progress = progress; _engine = engine; _logs = logs; _config = config;
            orchestrator.RunStarted += Started;
            orchestrator.RunEnded += Ended;
            orchestrator.RunQueuedReasonChanged += Queued;
            progress.Updated += Progressed;
            engine.LineWritten += Written;
            logs.RunAppended += Appended;
            _serving = Task.Run(ServeAsync);
            _relief = new Timer(_ => GiveMemoryBack(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        }

        /// <summary>U435: the service runs backups and checks itself on macOS
        /// and Linux (Windows' service starts a program for each, which ends
        /// with it). Once a minute passes with nothing running after some
        /// work, the memory that work used goes back to the system.</summary>
        private void GiveMemoryBack()
        {
            lock (_gate) if (_running.Count > 0) { Volatile.Write(ref _reliefDue, 1); return; }
            if (_orchestrator.SnapshotRunningBackupIds().Count > 0) { Volatile.Write(ref _reliefDue, 1); return; }
            if (Interlocked.Exchange(ref _reliefDue, 0) == 0) return;
            try { MemoryRelief.Release("the background service is idle"); }
            catch (Exception ex) { AppLogger.For<Server>().Debug(ex, "Could not give memory back"); }
        }

        /// <summary>A run's progress is announced at most twice a second, as
        /// Windows' service does: a backup of many small files writes a
        /// thousand lines a second, and each woke the window and whoever
        /// follows a run, with every running backup's last output (review,
        /// 30 December 2026, U463). What starts, stops or ends, at once.</summary>
        private void Touched(bool progress = false)
        {
            if (progress)
            {
                if (Interlocked.Exchange(ref _progressDue, 1) == 1) return;
                _ = Task.Delay(ProgressEvery).ContinueWith(_ => { Volatile.Write(ref _progressDue, 0); Announce(true); }, TaskScheduler.Default);
                return;
            }
            Announce(false);
        }

        internal static readonly TimeSpan ProgressEvery = TimeSpan.FromMilliseconds(500);
        private int _progressDue;

        private void Announce(bool progress)
        {
            Interlocked.Increment(ref _sequence);
            if (!progress) Interlocked.Increment(ref _stateSequence);
            Interlocked.Exchange(ref _changed, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        }

        private void Started(string backupId)
        {
            if (!_orchestrator.TryGetRunningRecord(backupId, out var record)) return;
            lock (_gate)
            {
                var run = new Run { RunId = record.Id, BackupId = backupId, Operation = "backup", StartedUtc = record.StartedUtc };
                _running[backupId] = run;
                _last = run;
            }
            Touched();
        }

        private void Ended(string backupId, RunRecord record)
        {
            Volatile.Write(ref _reliefDue, 1);
            if (Finish(backupId, record, backupOnly: true)) Touched();
        }

        private void Appended(RunRecord record)
        {
            if (record.BackupId is { } id && Finish(id, record, backupOnly: false)) Touched();
        }

        /// <summary>A run asked for that ended without its record: it ends as interrupted.</summary>
        private void Abandon(string backupId)
        {
            lock (_gate)
            {
                if (!_running.TryGetValue(backupId, out var run) || run.Operation == "backup") return;
                run.Move(run.Result is { } result ? ServiceRunPhases.EndOf(result) : ServiceRunPhase.Interrupted);
                _running.Remove(backupId);
                _finished[backupId] = run;
            }
            Touched();
        }

        private bool Finish(string backupId, RunRecord record, bool backupOnly, bool final = false)
        {
            lock (_gate)
            {
                if (!_running.TryGetValue(backupId, out var run)) return false;
                var kind = run.Operation switch { "check" => RunKind.Check, "prune" => RunKind.Prune, _ => RunKind.Backup };
                // A cleanup that waited follows its backup too: its record is one of them (U463).
                if (record.Kind != kind && !(run.FromActivity && record.Kind == RunKind.Prune) || backupOnly && kind != RunKind.Backup) return false;
                // A check's record is one of several: its run goes on while the
                // checks it is part of still run.
                if (kind != RunKind.Backup && !final && !string.IsNullOrEmpty(_progress.Snapshot(backupId)?.Activity)) { run.Result = record; return true; }
                run.Move(ServiceRunPhases.EndOf(record));
                run.Result = record;
                _running.Remove(backupId);
                _finished[backupId] = run;
                return true;
            }
        }

        private void Queued(string backupId, string reason)
        {
            lock (_gate) { if (_running.TryGetValue(backupId, out var run)) run.Queued = reason; else return; }
            // Said on the card of whoever started it, which waits for no progress.
            Touched();
        }

        private void Progressed(string backupId)
        {
            var activity = _progress.Snapshot(backupId)?.Activity ?? "";
            var state = false;
            lock (_gate)
            {
                if (!_running.TryGetValue(backupId, out var run))
                {
                    // A check on its own (scheduled, or after its backup).
                    if (activity.Length == 0 || _orchestrator.IsRunning(backupId)) return;
                    var started = new Run { RunId = Guid.NewGuid().ToString("N"), BackupId = backupId, Operation = "check", StartedUtc = DateTime.UtcNow, FromActivity = true };
                    _running[backupId] = started;
                    _last = started;
                    state = true;
                }
                // One asked for (StartAsync) ends with the result of all its checks.
                else if (run.FromActivity && activity.Length == 0)
                {
                    // Its checks ended: the last one's record is its result.
                    // One that had nothing to check saves none, and stayed
                    // listed: the backup looked busy until the service
                    // restarted, and Quit waited for it (review, 30 December 2026, U463).
                    run.Move(run.Result is { } result ? ServiceRunPhases.EndOf(result) : ServiceRunPhase.Completed);
                    _running.Remove(backupId);
                    _finished[backupId] = run;
                    state = true;
                }
            }
            Touched(progress: !state);
        }

        private void Written(string line)
        {
            lock (_gate)
            {
                // The run the line belongs to; with one running, that one.
                var owner = BackupOrchestrator.LineOwner.Value;
                Run? run;
                if (owner is not null) _running.TryGetValue(owner, out run);
                else run = _running.Count == 1 ? _running.Values.First() : null;
                if (run is null) return;
                var stamp = LogLineStamp.Prefix(DateTime.UtcNow);
                var kept = line.AsSpan(Math.Max(0, line.Length - ServiceActivity.TranscriptCharacters));
                run.TailEnd += (long)stamp.Length + kept.Length + Environment.NewLine.Length;
                run.Tail.Append(stamp).Append(kept).AppendLine();
                if (run.Tail.Length > ServiceActivity.TranscriptCharacters) run.Tail.Remove(0, run.Tail.Length - ServiceActivity.TranscriptCharacters / 2);
                if (run.Tail.Length > 0 && char.IsLowSurrogate(run.Tail[0])) run.Tail.Remove(0, 1);
            }
            Touched(progress: true);
        }

        /// <summary>The run started last, with each running one and the last
        /// finished one of each backup.</summary>
        internal ServiceActivity.Snapshot Activity()
        {
            lock (_gate)
            {
                var runs = _running.Values.Concat(_finished.Values.Where(f => !_running.ContainsKey(f.BackupId)))
                    .Select(r => Describe(r, withTail: _running.ContainsKey(r.BackupId) || ServiceActivity.JustEnded(r.Result))).ToArray();
                var top = _last is null ? new ServiceActivity.Snapshot(1, null, ServiceRunPhases.Name(ServiceRunPhase.Idle), null, null, null, null) : Describe(_last, withTail: true);
                return top with { Runs = runs.Length > 0 ? runs : null, Sequence = Interlocked.Read(ref _sequence), StateSequence = Interlocked.Read(ref _stateSequence) };
            }
        }

        /// <summary>With its latest lines only while it runs, or as the last
        /// one, as on Windows: each finished run's were sent with every change,
        /// up to too large an answer for many backups (U463).</summary>
        private ServiceActivity.Snapshot Describe(Run run, bool withTail)
        {
            var progress = ServiceActivity.Capture(run.BackupId, _progress, run.Queued, run.Result is null ? null : ServiceActivity.Metadata(run.Result));
            if (ServiceRunPhases.HasEnded(run.Phase)) progress = progress with { Sources = [], Destinations = [] };
            _orchestrator.TryGetRunningRecord(run.BackupId, out var record);
            progress = progress with
            {
                TranscriptTail = withTail ? run.Tail.ToString() : "", TranscriptEnd = run.TailEnd,
                LogRunId = run.Result?.Id ?? (run.Operation == "backup" ? record?.Id ?? run.RunId : null),
                QueuedSeconds = _orchestrator.QueuedTime(run.BackupId).TotalSeconds,
            };
            return new ServiceActivity.Snapshot(1, run.RunId, run.State, run.BackupId, run.Operation, run.StartedUtc, progress);
        }

        private async Task ServeAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    // The folder is the snapshot helper's: waits for it.
                    var path = SocketPath(_executable);
                    if (!Directory.Exists(Path.GetDirectoryName(path)))
                    {
                        await Task.Delay(TimeSpan.FromSeconds(5), _stop.Token).ConfigureAwait(false);
                        continue;
                    }
                    if (File.Exists(path)) File.Delete(path);
                    var making = path + ".new";
                    if (File.Exists(making)) File.Delete(making);
                    using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    listener.Bind(new UnixDomainSocketEndPoint(making));
                    File.SetUnixFileMode(making, (UnixFileMode)0b110_000_000);
                    listener.Listen(16);
                    File.Move(making, path);
                    _listener = listener;
                    AppLogger.For<Server>().Information("The background service answers the window at {Path}", path);
                    while (!_stop.IsCancellationRequested)
                    {
                        var client = await listener.AcceptAsync(_stop.Token).ConfigureAwait(false);
                        _ = Task.Run(() => AnswerAsync(client));
                    }
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
                catch (Exception ex) when (ex is IOException or SocketException or UnauthorizedAccessException)
                {
                    AppLogger.For<Server>().Warning(ex, "The window's socket could not be set up; trying again");
                    try { await Task.Delay(TimeSpan.FromSeconds(10), _stop.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                }
            }
        }

        private async Task AnswerAsync(Socket client)
        {
            using (client)
            {
                try
                {
                    using var first = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    first.CancelAfter(TimeSpan.FromSeconds(10));
                    var line = await ReadLineAsync(client, first.Token).ConfigureAwait(false);
                    if (line is null) return;
                    var request = JsonSerializer.Deserialize<Request>(line, ServiceJson.Tolerant) ?? throw new InvalidDataException();
                    // A revision's files (U405): answered in several lines.
                    if (request.Command == "list") { await ListAsync(request, client).ConfigureAwait(false); return; }
                    var reply = request.Command switch
                    {
                        "activity" => ServiceActivity.Encode(Activity()),
                        "activity-wait" or "state-wait" => await WaitAsync(request.Known, request.Command == "state-wait", client).ConfigureAwait(false),
                        "cancel" => Cancel(request.RunId),
                        "start" => await StartAsync(request).ConfigureAwait(false),
                        "select" => Select(request),
                        _ => JsonSerializer.SerializeToUtf8Bytes(new Reply("request-rejected"), ServiceJson.Strict),
                    };
                    await client.SendAsync(Line(reply), SocketFlags.None, _stop.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or JsonException or InvalidDataException) { }
            }
        }

        /// <summary>Two listings at a time: each loads the repository's index.</summary>
        private readonly SemaphoreSlim _listings = new(2, 2);

        /// <summary>Lists a revision for the window with this service's engine
        /// and its filled cache (U405); stops if the window goes away.</summary>
        private async Task ListAsync(Request request, Socket client)
        {
            using var stream = new NetworkStream(client, ownsSocket: false);
            using var listening = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            async Task Send(byte[] frame, CancellationToken token) => await stream.WriteAsync(Line(frame), token).ConfigureAwait(false);
            if (!await _listings.WaitAsync(0).ConfigureAwait(false))
            {
                await Send(ServiceListing.Failed("The background service is already listing two revisions."), listening.Token).ConfigureAwait(false);
                return;
            }
            // The window sends nothing more: a read that ends means it went away.
            var gone = stream.ReadAsync(new byte[1], listening.Token).AsTask()
                .ContinueWith(_ => { try { listening.Cancel(); } catch (ObjectDisposedException) { } }, TaskScheduler.Default);
            try
            {
                try { await _config.ReloadIfChangedAsync(listening.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { /* the settings as last read */ }
                await ServiceListing.ServeAsync(new ServiceListing.Request(request.BackupId ?? "", request.SourcePath ?? "", request.DestinationId ?? "",
                    request.StorageName ?? "", request.SnapshotId ?? ""), _config.Current, _engine, Send, listening.Token).ConfigureAwait(false);
            }
            finally
            {
                _listings.Release();
                try { listening.Cancel(); } catch (ObjectDisposedException) { }
                try { await gone.ConfigureAwait(false); } catch (Exception) { /* cancelled */ }
            }
        }

        private async Task<byte[]> WaitAsync(long known, bool stateOnly, Socket client)
        {
            using var stream = new NetworkStream(client, ownsSocket: false);
            await WaitUntilChangedAsync(() => stateOnly ? Interlocked.Read(ref _stateSequence) : Interlocked.Read(ref _sequence),
                known, () => Volatile.Read(ref _changed).Task, stream, _stop.Token).ConfigureAwait(false);
            return ServiceActivity.Encode(Activity());
        }

        /// <summary>Returns once <paramref name="seen"/> differs from <paramref name="known"/>;
        /// throws when the window goes away first (it sends nothing more until answered).</summary>
        private static async Task WaitUntilChangedAsync(Func<long> seen, long known, Func<Task> changed, Stream client, CancellationToken stop)
        {
            using var listening = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var gone = client.ReadAsync(new byte[1], listening.Token).AsTask();
            try
            {
                while (seen() == known)
                {
                    var next = changed();
                    if (seen() != known) break;
                    if (await Task.WhenAny(next, gone, Task.Delay(Timeout.Infinite, listening.Token)).ConfigureAwait(false) == gone)
                        throw new IOException("The window stopped waiting.");
                    stop.ThrowIfCancellationRequested();
                }
            }
            finally
            {
                listening.Cancel();
                try { await gone.ConfigureAwait(false); } catch (Exception) { /* cancelled */ }
            }
        }

        private byte[] Cancel(string? runId)
        {
            string? backupId;
            lock (_gate) backupId = _running.Values.FirstOrDefault(r => r.RunId == runId)?.BackupId;
            if (backupId is null) return JsonSerializer.SerializeToUtf8Bytes(new Reply("not-running"), ServiceJson.Strict);
            // Only someone pressing Stop sends this (U242).
            _orchestrator.CancelRun(backupId, RunRecord.StoppedByYouReason);
            lock (_gate) if (_running.TryGetValue(backupId, out var run)) run.Move(ServiceRunPhase.Stopping);
            Touched();
            return JsonSerializer.SerializeToUtf8Bytes(new Reply(null, runId), ServiceJson.Strict);
        }

        /// <summary>The backups a command runs: the one named (with automatic
        /// backups off too, as Run now), or without a name those with
        /// automatic backups on (U171).</summary>
        private byte[] Select(Request request)
        {
            try { _config.ReloadIfChangedAsync(_stop.Token).GetAwaiter().GetResult(); }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            { return JsonSerializer.SerializeToUtf8Bytes(new Reply("The settings could not be read: " + ex.Message), ServiceJson.Strict); }
            if (request.BackupName is null && request.Operation != "backup")
                return JsonSerializer.SerializeToUtf8Bytes(new Reply("Name the backup to check or clean up."), ServiceJson.Strict);
            var backups = request.BackupName is null
                ? _config.Current.Backups.Where(b => b.Enabled).ToArray()
                : _config.Current.Backups.Where(b => string.Equals(b.Name, request.BackupName, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (backups.Length > 1 && request.BackupName is not null)
                return JsonSerializer.SerializeToUtf8Bytes(new Reply("More than one backup has this name. Give them distinct names before running this command."), ServiceJson.Strict);
            return JsonSerializer.SerializeToUtf8Bytes(new Reply(Backups: backups.Select(b => new[] { b.Id, b.Name }).ToArray()), ServiceJson.Strict);
        }

        private async Task<byte[]> StartAsync(Request request)
        {
            static byte[] Answer(string? error) => JsonSerializer.SerializeToUtf8Bytes(new Reply(error), ServiceJson.Strict);
            if (request.Operation is not ("backup" or "check" or "prune") || string.IsNullOrEmpty(request.BackupId)) return Answer("request-rejected");
            // The window saved its changes just before: read them.
            try { await _config.ReloadIfChangedAsync(_stop.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return Answer("The settings could not be read: " + ex.Message); }
            var backup = _config.Current.Backups.FirstOrDefault(b => b.Id == request.BackupId);
            if (backup is null) return Answer("This backup isn't saved yet. Save it, then run it.");
            lock (_gate) if (_running.ContainsKey(backup.Id) || _orchestrator.IsRunning(backup.Id)) return Answer("busy");
            if (request.Operation != "backup")
            {
                // A check or cleanup: listed at once, so the window and the
                // command line follow it; its saved record ends it.
                lock (_gate)
                {
                    var listed = new Run { RunId = Guid.NewGuid().ToString("N"), BackupId = backup.Id, Operation = request.Operation!, StartedUtc = DateTime.UtcNow };
                    _running[backup.Id] = listed;
                    _last = listed;
                }
                Touched();
                _ = Task.Run(async () =>
                {
                    if (!new SessionTaskControl().TryBeginUnattended(out var maintenanceLease)) { Abandon(backup.Id); return; }
                    using (maintenanceLease)
                    {
                        using var run = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, maintenanceLease?.Token ?? CancellationToken.None);
                        try
                        {
                            var record = request.Operation == "prune"
                                ? await _orchestrator.RunPruneAsync(backup, run.Token).ConfigureAwait(false)
                                : await _orchestrator.RunCheckAsync(backup, run.Token).ConfigureAwait(false);
                            // Every check saved its own; the run ends with them all.
                            if (Finish(backup.Id, record, backupOnly: false, final: true)) Touched();
                        }
                        catch (Exception ex) { AppLogger.For<Server>().Warning(ex, "The {Operation} the window asked for ended with an error", request.Operation); }
                        finally { Abandon(backup.Id); }
                    }
                });
                return Answer(null);
            }
            // Null once it runs; otherwise why nothing did: whoever asked
            // waited for a run that never came (U463).
            var started = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Heard(string id) { if (id == backup.Id) started.TrySetResult(null); }
            _orchestrator.RunStarted += Heard;
            _ = Task.Run(async () =>
            {
                if (!new SessionTaskControl().TryBeginUnattended(out var lease)) { started.TrySetResult(SessionTaskControl.PausedMessage); return; }
                using (lease)
                {
                    using var run = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, lease?.Token ?? CancellationToken.None);
                    BackupOrchestrator.ConditionsWaived.Value = new WaivedConditions(request.WaiveBattery, request.WaiveMetered);
                    // Cut short by a restart or Quit, it is resumed (U312, U316).
                    var asked = DateTime.UtcNow;
                    RunRecord? record = null;
                    var marker = DesktopRunMarker.Begin(AppPaths.ConfigRoot, backup.Id, keep: () => ScheduleLoop.HeldForUpdate || run.IsCancellationRequested && !StopsByYou.Marks(backup.Id, asked));
                    var ended = "";
                    try { ended = (record = await _orchestrator.RunBackupAsync(ScheduledRuns.ForTargets(backup, request.OnlyTargets), run.Token).ConfigureAwait(false)).Summary; }
                    catch (Exception ex) { AppLogger.For<Server>().Warning(ex, "The run the window asked for ended with an error"); ended = ex.Message; }
                    finally { DesktopRunMarker.Finished(AppPaths.ConfigRoot, backup.Id); marker.Dispose(); started.TrySetResult(ended); }
                    // Quit leaves this service running: marked as this
                    // process's run, it was resumed only once the service
                    // itself started again (review, 29 December 2026, U463).
                    if (DesktopSchedule.CutByQuit(record, lease?.Token ?? default, _stop.Token, backup.Id, asked))
                        try { DesktopRunMarker.Abandon(AppPaths.ConfigRoot, backup.Id); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLogger.For<Server>().Warning(ex, "Could not note that Quit stopped this backup"); }
                }
            });
            try { return Answer(await started.Task.WaitAsync(TimeSpan.FromSeconds(20), _stop.Token).ConfigureAwait(false)); }
            catch (TimeoutException) { return Answer(null); }
            finally { _orchestrator.RunStarted -= Heard; }
        }

        /// <summary>The service ends: the runs the window asked for stop now,
        /// marked to resume, instead of holding the shutdown for 30 seconds.</summary>
        internal void StopRuns() => _stop.Cancel();

        public void Dispose()
        {
            _stop.Cancel();
            _relief.Dispose();
            _orchestrator.RunStarted -= Started;
            _orchestrator.RunEnded -= Ended;
            _orchestrator.RunQueuedReasonChanged -= Queued;
            _progress.Updated -= Progressed;
            _engine.LineWritten -= Written;
            _logs.RunAppended -= Appended;
            try { _listener?.Dispose(); } catch (ObjectDisposedException) { }
            try { if (File.Exists(SocketPath(_executable))) File.Delete(SocketPath(_executable)); } catch (IOException) { }
        }
    }
}
