using System;
using Backspace.Models;
using Backspace.ViewModels;

namespace Backspace.Services;

/// <summary>
/// A single static event hub other VMs can raise to request sidebar
/// nav changes (Go) or to seed the Restore wizard with a specific
/// backup before navigating to it (PreselectRestoreBackup). Avoids
/// coupling child VMs to the parent nav state.
/// </summary>
public static class AppNavigator
{
    public static event Action<NavItem>? Requested;
    public static event Action<string, string>? RunDetailsRequested;

    /// <summary>Raised when a caller wants the Restore wizard to land
    /// with a specific backup already chosen — used by the per-backup
    /// "Restore files" button on the BackupCard so the wizard skips
    /// the pick-step.</summary>
    public static event Action<Backup>? RestorePreselectRequested;

    /// <summary>
    /// Raised when a non-backup live-activity stream begins (the
    /// Restore wizard entering Progress, or a Test restore drill
    /// kicking off). The optional <c>backupName</c> tells subscribers
    /// which backup the activity belongs to so the LogsView can
    /// switch SelectedBackup before flipping into Live mode — that
    /// way once the run ends and the persisted RunRecord lands in
    /// that backup's history, the user is already viewing it.
    /// Subscribers should tolerate a null name (legacy callers /
    /// system-level activity).
    /// </summary>
    public static event Action<string?>? LiveActivityStarted;

    public static void Go(NavItem target) => Requested?.Invoke(target);

    /// <summary>What a click on a notification opens. The window comes first:
    /// closed to the tray, its pages may not exist any more (U435), nobody
    /// heard where to go, and the window opened on Backups instead of the
    /// failed run (review, 30 December 2026, U463).</summary>
    public static void OpenWindowThen(Action go)
    {
        void Open()
        {
            (Avalonia.Application.Current as App)?.RestoreMainWindow();
            go();
        }
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) Open();
        else Avalonia.Threading.Dispatcher.UIThread.Post(Open);
    }

    /// <summary>Navigate and select the record described by a notification.</summary>
    public static void OpenRun(string backupId, string runId)
    {
        void Open()
        {
            Requested?.Invoke(NavItem.Logs);
            RunDetailsRequested?.Invoke(backupId, runId);
        }
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) Open();
        else Avalonia.Threading.Dispatcher.UIThread.Post(Open);
    }

    /// <summary>Asked to show a backup's live output (U216): its history's
    /// "Open live log" on the run going on now.</summary>
    public static event Action<string>? LiveRequested;

    /// <summary>Activity &amp; logs, on this backup's run going on now.</summary>
    public static void OpenLive(string backupId)
    {
        void Open()
        {
            Requested?.Invoke(NavItem.Logs);
            LiveRequested?.Invoke(backupId);
        }
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) Open();
        else Avalonia.Threading.Dispatcher.UIThread.Post(Open);
    }

    public static void PreselectRestoreBackup(Backup backup) =>
        RestorePreselectRequested?.Invoke(backup);

    public static void SignalLiveActivity(string? backupName = null) =>
        LiveActivityStarted?.Invoke(backupName);
}
