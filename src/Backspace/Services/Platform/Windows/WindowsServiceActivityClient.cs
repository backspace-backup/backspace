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
            if (SystemService.Status(binding.ServiceName) != System.ServiceProcess.ServiceControllerStatus.Running) return null;
            return binding.CanRun ? await ServiceActivity.ReadAsync(binding, token).ConfigureAwait(false) : null;
        }, (id, token) => ServiceActivity.CancelAsync(ServiceWorkerBinding.LoadForOwner(root), id, token), async (known, stateOnly, token) =>
        {
            if (ServiceWorkerBinding.ForDesktop(root) is not { } binding) return null;
            if (SystemService.Status(binding.ServiceName) != System.ServiceProcess.ServiceControllerStatus.Running) return null;
            return binding.CanRun ? await ServiceActivity.WaitAsync(binding, known, stateOnly, token).ConfigureAwait(false) : null;
        });
        return monitor;
    }
}
