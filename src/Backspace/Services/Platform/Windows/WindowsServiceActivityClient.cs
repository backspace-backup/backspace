using System;
using System.Threading;
using System.Threading.Tasks;

namespace Backspace.Services.Platform.Windows;

/// <summary>The Windows service's activity for the desktop, over its pipes.</summary>
internal static class WindowsServiceActivityClient
{
    /// <param name="root">The portable copy; this one by default. The
    /// installed-service test (U246) follows a copy it set up.</param>
    internal static BackgroundServiceActivity? Create(string? root = null)
    {
        root ??= AppContext.BaseDirectory.TrimEnd('\\');
        if (!ServicePortableLayout.IsPortableConfig(root, AppPaths.ConfigRoot)) return null;
        var monitor = new BackgroundServiceActivity(async token =>
        {
            if (ServiceWorkerBinding.ForDesktop(root) is not { } binding) return null;
            // A stopped service (after Quit) has nothing running.
            if (!await RunningAsync(binding.ServiceName, token).ConfigureAwait(false)) return null;
            return binding.CanRun ? await ServiceActivity.ReadAsync(binding, token).ConfigureAwait(false) : null;
        }, (id, token) => ServiceActivity.CancelAsync(ServiceWorkerBinding.LoadForOwner(root), id, token), async (known, stateOnly, token) =>
        {
            if (ServiceWorkerBinding.ForDesktop(root) is not { } binding) return null;
            if (!await RunningAsync(binding.ServiceName, token).ConfigureAwait(false)) return null;
            return binding.CanRun ? await ServiceActivity.WaitAsync(binding, known, stateOnly, token).ConfigureAwait(false) : null;
        });
        // The service writes its run status when a run starts and ends (U394).
        monitor.WakeOnFile(SystemService.DataDirectoryFor(root), "service-run-status.json");
        return monitor;
    }

    /// <summary>A service still starting is waited for (up to <see cref="StartWait"/>):
    /// read at that moment, it counted as stopped, and the window then waited for
    /// nothing while the service caught up two backups (U394).</summary>
    internal static readonly TimeSpan StartWait = TimeSpan.FromSeconds(30);

    private static Task<bool> RunningAsync(string serviceName, CancellationToken token) => Task.Run(() =>
    {
        if (SystemService.Status(serviceName) == System.ServiceProcess.ServiceControllerStatus.StartPending)
        {
            try
            {
                using var controller = new System.ServiceProcess.ServiceController(serviceName);
                controller.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Running, StartWait);
            }
            catch (Exception ex) when (ex is System.ServiceProcess.TimeoutException or InvalidOperationException) { /* read as it is */ }
        }
        return SystemService.Status(serviceName) == System.ServiceProcess.ServiceControllerStatus.Running;
    }, token);
}
