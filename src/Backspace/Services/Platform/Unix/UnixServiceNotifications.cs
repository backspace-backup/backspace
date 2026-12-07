using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;

namespace Backspace.Services.Platform.Unix;

/// <summary>
/// The alerts of the macOS and Linux background service's runs, shown by the
/// window (U332; owner, 7 December 2026: "This is not feature parity!"). The
/// service has no desktop: it saves each alert in the settings folder
/// (<see cref="ServiceNotificationQueue"/>), and the window shows it, with its
/// sound, as it shows its own; then it is removed. Saved while Backspace was
/// closed, it shows when Backspace opens. As on Windows, nothing looks on a
/// timer: the window looks when it starts and when a run of the service
/// starts or ends.
/// </summary>
internal sealed class UnixServiceNotifications : IDisposable
{
    private readonly ServiceNotificationQueue _queue;
    private readonly Func<BackgroundNotification, CancellationToken, Task> _present;
    private readonly Func<bool> _ready;
    private readonly CancellationTokenSource _stop = new();
    private TaskCompletionSource _news = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal UnixServiceNotifications(ServiceNotificationQueue queue, Func<BackgroundNotification, CancellationToken, Task> present, Func<bool> ready)
    { _queue = queue; _present = present; _ready = ready; }

    /// <summary>Where the service saves its alerts: the settings folder.</summary>
    internal static ServiceNotificationQueue Queue() => new(AppPaths.ConfigRoot);

    internal static UnixServiceNotifications? Start(NotificationService notifier)
    {
        if (OperatingSystem.IsWindows() || UnixBackgroundService.IsHost) return null;
        static bool Ready() => !App.QuitRequested;
        var monitor = new UnixServiceNotifications(Queue(), async (notice, token) =>
        {
            var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!Ready()) return;
                var delivery = notifier.NotifyAsync(notice.Title, notice.Detail, notice.Severity,
                    () => Open(notice), null, new Models.NotificationChannels { Toast = notice.Toast, Sound = notice.Sound, Email = false },
                    onPresented: () => shown.TrySetResult(), canPresent: Ready);
                _ = delivery.ContinueWith(t => shown.TrySetException(t.Exception!.GetBaseException()),
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            });
            await shown.Task.WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        }, Ready);
        _ = monitor.PollAsync();
        return monitor;
    }

    private static void Open(BackgroundNotification notice)
    {
        if (notice.BackupId is { } backup && notice.RunId is { } run) AppNavigator.OpenRun(backup, run);
        else AppNavigator.Go(ViewModels.NavItem.Settings);
        if (Avalonia.Application.Current is App app) app.RestoreMainWindow();
    }

    /// <summary>Shows the oldest saved alert, if any; true when one was shown.</summary>
    internal async Task<bool> DeliverOneAsync(CancellationToken token)
    {
        if (!_ready()) return false;
        if (_queue.Take() is not { } claim) return false;
        if (!_ready()) return false; // Its lease runs out; it is shown later.
        await _present(claim.Notice, token).ConfigureAwait(false);
        if (!_queue.Acknowledge(claim.Notice.Id, claim.Receipt)) throw new IOException("The alert's receipt was not saved; it may be shown again.");
        return true;
    }

    private async Task PollAsync()
    {
        BackgroundServiceActivity.ActivityChanged += News;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var news = Volatile.Read(ref _news).Task;
                var delivered = false;
                try { delivered = await DeliverOneAsync(_stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
                catch (Exception ex) { AppLogger.For<UnixServiceNotifications>().Warning(ex, "The background service's alerts remain saved"); }
                // A backlog is spaced out, not a stack of alerts at sign-in.
                if (delivered) { await Task.Delay(TimeSpan.FromSeconds(10), _stop.Token).ConfigureAwait(false); continue; }
                await news.WaitAsync(_stop.Token).ConfigureAwait(false);
                // The alert is saved as the run ends: a moment for it to land.
                await Task.Delay(TimeSpan.FromSeconds(1), _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        finally { BackgroundServiceActivity.ActivityChanged -= News; }
    }

    private void News() => Interlocked.Exchange(ref _news, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    public void Dispose() => _stop.Cancel();
}
