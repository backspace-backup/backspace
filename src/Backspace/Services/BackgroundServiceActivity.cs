using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Backspace.Services;

/// <summary>
/// What the background service is doing, for the desktop, independent of the
/// selected page (U224, owner, 13 November 2026: "I want this to be purely
/// event based! So no polling"). The app keeps one request open that the
/// service answers when something changes: while the window is shown, every
/// change (a run's progress, at most twice a second); while it is hidden, only
/// a run starting, stopping or ending. Nothing is asked on a timer, with one
/// exception, the watchdog: while a run is going, a worker reports at least
/// every <see cref="WorkerHeartbeat"/>; when nothing has been heard for
/// <see cref="Watchdog"/> (twelve times that), the app asks once whether the
/// run is still moving. A failed read retains the last known operation; it
/// never declares success.
/// </summary>
internal sealed class BackgroundServiceActivity : IDisposable
{
    private readonly Func<CancellationToken, Task<ServiceActivity.Snapshot?>> _read;
    private readonly Func<string, CancellationToken, Task> _cancel;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    internal ServiceActivity.Snapshot? Current { get; private set; }
    internal string? Error { get; private set; }
    internal event Action? Changed;

    /// <summary>Asks the service for its activity once it differs from the
    /// sequence given (U224): the answer comes when something changes; with
    /// stateOnly, when a run starts, stops or ends.</summary>
    private readonly Func<long, bool, CancellationToken, Task<ServiceActivity.Snapshot?>>? _wait;

    /// <summary>Raised when a run of the service started, stopped or ended
    /// (not for its progress): background alerts look for news then (U224).</summary>
    internal static event Action? ActivityChanged;

    /// <summary>A worker reports its run at least this often, even when nothing
    /// moves (ServiceWorkerActivity); the service gives up on one silent for a minute.</summary>
    internal static readonly TimeSpan WorkerHeartbeat = TimeSpan.FromSeconds(10);

    /// <summary>Silent this long while a run is going, the app asks once
    /// whether it still moves: twelve heartbeats.</summary>
    internal static TimeSpan Watchdog = WorkerHeartbeat * 12;

    internal BackgroundServiceActivity(Func<CancellationToken, Task<ServiceActivity.Snapshot?>> read,
        Func<string, CancellationToken, Task> cancel, Func<long, bool, CancellationToken, Task<ServiceActivity.Snapshot?>>? wait = null)
    { _read = read; _cancel = cancel; _wait = wait; }

    /// <summary>The app started something in the service (Run now), or
    /// started the service itself (opening Backspace after Quit, U394): ask
    /// now, so a monitor that had nothing to wait for hears it.</summary>
    internal static void Poke()
    {
        // Counted, so a poke while the monitor was still asking (and about to
        // wait) is not lost: the window opened after Quit, asked while the
        // service was still starting, then waited for nothing while the
        // service caught up two backups (owner, 13 December 2026, U394).
        Interlocked.Increment(ref _pokes);
        try { Poked?.Invoke(); } catch { /* a listener can't stop the app */ }
    }
    private static event Action? Poked;
    private static long _pokes;

    /// <summary>The desktop's monitor of this copy's background service: the
    /// Windows service (its pipes) or the macOS and Linux one (its socket,
    /// U332); null without one.</summary>
    /// <param name="root">The portable copy; this one by default. The
    /// installed-service test (U246) follows a copy it set up.</param>
    /// <summary>Asks this copy's running service to list a revision; null
    /// when there is none running or it can't (the window then lists it).</summary>
    private static Func<ServiceListing.Request, IProgress<int>?, Action<System.Collections.Generic.IReadOnlyList<RevisionTreeNode>>?, CancellationToken,
        Task<System.Collections.Generic.IReadOnlyList<RevisionTreeNode>?>> ListingRoute(string? root) => async (request, progress, onNodes, token) =>
    {
#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            root ??= AppContext.BaseDirectory.TrimEnd('\\');
            if (Platform.Windows.ServiceWorkerBinding.ForDesktop(root) is not { CanRun: true } binding
                || Platform.Windows.SystemService.Status(binding.ServiceName) != System.ServiceProcess.ServiceControllerStatus.Running) return null;
            return await ServiceActivity.ListAsync(binding, request, progress, onNodes, token).ConfigureAwait(false);
        }
#endif
        if (!OperatingSystem.IsWindows()) return await Platform.Unix.UnixServiceActivity.ListAsync(request, progress, onNodes, token).ConfigureAwait(false);
        return null;
    };

    internal static BackgroundServiceActivity? ForDesktop(string? root = null)
    {
        BackgroundServiceActivity? monitor = null;
#if WINDOWS
        if (OperatingSystem.IsWindows()) monitor = Platform.Windows.WindowsServiceActivityClient.Create(root);
#endif
        if (!OperatingSystem.IsWindows()) monitor = Platform.Unix.UnixServiceActivity.ForDesktop();
        if (monitor is not null) _ = monitor.PollAsync();
        // A revision the window has not opened is listed by the service, with
        // the cache its backups filled (U405).
        ServiceListing.Route = monitor is null ? null : ListingRoute(root);
        return monitor;
    }

    internal async Task RefreshAsync(CancellationToken token, bool waitForChange = false, bool stateOnly = false)
    {
        if (!await _gate.WaitAsync(0, token).ConfigureAwait(false)) return;
        var before = Current;
        try
        {
            // Nothing heard yet (just started, or the service was unreachable):
            // read the activity first. Waiting needs a sequence to differ from;
            // the "-1" sent before was refused by the service, so the window
            // never saw a service run nor could stop it (1.1.41-1.1.42, U246).
            var next = waitForChange && _wait is not null && Current is { } heard
                ? await _wait(stateOnly ? heard.StateSequence : heard.Sequence, stateOnly, token).ConfigureAwait(false)
                : await _read(token).ConfigureAwait(false);
            // A restarted service retains the interrupted host run ID but may
            // not know its display metadata. Preserve only this same run's
            // previously authenticated identity, never a different run.
            if (next is { BackupId: null, RunId: not null } && next.RunId == Current?.RunId)
                next = next with { BackupId = Current.BackupId, Operation = Current.Operation, StartedUtc = Current.StartedUtc };
            if (next is null && (Current?.State is "starting" or "running" or "stopping" or "unknown" || ServiceActivity.AnyRunning(Current)))
                throw new IOException("The running background backup is no longer reachable.");
            Current = next; Error = null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception)
        { Error = "Cannot reach the background backup service. Its last known activity is shown; completion has not been confirmed."; }
        finally { _gate.Release(); }
        try { Changed?.Invoke(); } catch { /* One view cannot stop polling. */ }
        if (Current?.StateSequence != before?.StateSequence || (Current is null) != (before is null))
            try { ActivityChanged?.Invoke(); } catch { /* a listener can't stop the app */ }
    }

    internal Task CancelAsync(string runId, CancellationToken token) => _cancel(runId, token);

    /// <summary>Without a service that can wait (tests only): once a second
    /// while the window is shown, every five seconds while it is hidden.</summary>
    internal static TimeSpan IdleOrBusyDelay(bool windowShown) =>
        windowShown ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(5);

    private static volatile bool _windowShown;
    private static event Action? WindowOpened;

    /// <summary>Whether Backspace's window is on screen; set by the app.
    /// Showing it asks the service at once, for every change from then on.</summary>
    internal static bool WindowShown
    {
        get => _windowShown;
        set
        {
            var opened = value && !_windowShown;
            _windowShown = value;
            if (opened) try { WindowOpened?.Invoke(); } catch { /* a listener can't stop the app */ }
        }
    }

    private async Task PollAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                if (_wait is null)
                {
                    await RefreshAsync(_stop.Token).ConfigureAwait(false);
                    await WakeableDelay(IdleOrBusyDelay(WindowShown), pokes: null).ConfigureAwait(false);
                    continue;
                }
                var shown = WindowShown;
                var pokes = Interlocked.Read(ref _pokes);
                var running = ServiceActivity.AnyRunning(Current);
                var heard = Current?.Sequence;
                // One request, answered when something changes. Showing the
                // window ends a hidden wait at once: from then on every change.
                var watchdogFired = false;
                using (var wait = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
                {
                    void Shown() { try { wait.Cancel(); } catch (ObjectDisposedException) { } }
                    if (!shown) WindowOpened += Shown;
                    using var watchdog = running ? new Timer(_ => { watchdogFired = true; Shown(); }, null, Watchdog, Timeout.InfiniteTimeSpan) : null;
                    try { await RefreshAsync(wait.Token, waitForChange: true, stateOnly: !shown).ConfigureAwait(false); }
                    finally { WindowOpened -= Shown; }
                }
                _stop.Token.ThrowIfCancellationRequested();
                if (watchdogFired)
                {
                    // Silent for twelve heartbeats while a run goes: ask once.
                    LastWatchdogUtc = DateTime.UtcNow;
                    await RefreshAsync(_stop.Token).ConfigureAwait(false);
                    if (Error is null && ServiceActivity.AnyRunning(Current) && Current?.Sequence == heard)
                    {
                        Error = "The background backup has not reported any progress for a while. It may still be running; completion has not been confirmed.";
                        try { Changed?.Invoke(); } catch { /* One view cannot stop it. */ }
                    }
                    continue;
                }
                if (Error is not null || Current is null)
                {
                    // The service can't be reached (restarting, say): tried
                    // again after the watchdog's time, only while that lasts.
                    // No service at all: nothing to ask until the window is
                    // shown or Backspace starts a run there.
                    await WakeableDelay(Error is not null ? Watchdog : Timeout.InfiniteTimeSpan, pokes).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    /// <summary>When the watchdog last asked (tests).</summary>
    internal DateTime? LastWatchdogUtc { get; private set; }

    /// <summary>Waits, or less when the window is shown again or Backspace
    /// starts a run or the service; not at all when it was poked since
    /// <paramref name="pokes"/> was read.</summary>
    private async Task WakeableDelay(TimeSpan delay, long? pokes)
    {
        var wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Woken() => wake.TrySetResult();
        WindowOpened += Woken;
        Poked += Woken;
        if (pokes is { } seen && Interlocked.Read(ref _pokes) != seen) wake.TrySetResult();
        try { await Task.WhenAny(Task.Delay(delay, _stop.Token), wake.Task).ConfigureAwait(false); }
        finally { WindowOpened -= Woken; Poked -= Woken; }
        _stop.Token.ThrowIfCancellationRequested();
    }

    /// <summary>Tests: start the loop.</summary>
    internal void StartPolling() => _ = PollAsync();

    /// <summary>Pokes counted so far (tests).</summary>
    internal static long Pokes => Interlocked.Read(ref _pokes);

    private FileSystemWatcher? _signal;

    /// <summary>Wakes the monitor when the service writes <paramref name="fileName"/>
    /// in <paramref name="directory"/>: its run status on Windows (written when
    /// a run starts and ends), its socket on macOS and Linux (made when it
    /// starts). However the service was started (Windows at startup, another
    /// window, its own recovery after a crash), the window hears it from the
    /// system's own file notification, without asking on a timer (U394, owner,
    /// 14 December 2026: "ensure perfect sync between the service and what the
    /// app shows"; U224: no polling). A folder not there yet is waited for in
    /// its parent.</summary>
    internal void WakeOnFile(string directory, string fileName)
    {
        try
        {
            directory = Path.TrimEndingDirectorySeparator(directory);
            if (Directory.Exists(directory))
            {
                var watcher = new FileSystemWatcher(directory, fileName)
                { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size };
                watcher.Created += (_, _) => Poke();
                watcher.Changed += (_, _) => Poke();
                watcher.Deleted += (_, _) => Poke();
                watcher.Renamed += (_, _) => Poke();
                watcher.EnableRaisingEvents = true;
                Swap(watcher);
                return;
            }
            if (Path.GetDirectoryName(directory) is not { Length: > 0 } parent || !Directory.Exists(parent)) return;
            var waiting = new FileSystemWatcher(parent, Path.GetFileName(directory)) { NotifyFilter = NotifyFilters.DirectoryName };
            waiting.Created += (_, _) => { WakeOnFile(directory, fileName); Poke(); };
            waiting.Renamed += (_, _) => { WakeOnFile(directory, fileName); Poke(); };
            waiting.EnableRaisingEvents = true;
            Swap(waiting);
            // Made between the look and the watch: not missed.
            if (Directory.Exists(directory)) WakeOnFile(directory, fileName);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // Without the notification the monitor works as before: showing
            // the window, or a run Backspace starts, asks the service.
            AppLogger.For(nameof(BackgroundServiceActivity)).Information(ex, "Can't watch {Directory} for the background service", directory);
        }
    }

    private void Swap(FileSystemWatcher next)
    {
        var previous = Interlocked.Exchange(ref _signal, next);
        if (previous is not null && !ReferenceEquals(previous, next)) { previous.EnableRaisingEvents = false; previous.Dispose(); }
        if (_stop.IsCancellationRequested) next.Dispose();
    }

    public void Dispose()
    {
        _stop.Cancel();
        Interlocked.Exchange(ref _signal, null)?.Dispose();
    }
}
