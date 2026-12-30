using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services.Platform;

namespace Backspace.Services;

/// <summary>The tray app's part of the schedule (U043, 31 October 2026).
/// Without the background service it runs due backups in this process, so
/// they run while Backspace runs and stop when it quits. With the service, it
/// only makes sure the service is running. Started by the desktop app, never
/// by tests or command-line runs. On macOS and Linux the background service
/// is this same loop in a windowless copy of the program (U332).</summary>
internal static class DesktopSchedule
{
    private static ScheduleLoop? _loop;
    private static readonly CancellationTokenSource _stop = new();
    /// <summary>This process is the macOS or Linux background service.</summary>
    internal static bool IsBackgroundService { get; private set; }
    internal static string StatePath => Path.Combine(AppPaths.ConfigRoot, IsBackgroundService ? "schedule-state-service.json" : "schedule-state.json");

    internal static bool ServiceOwnsSchedules
    {
        get
        {
#if WINDOWS
            if (OperatingSystem.IsWindows())
                return Platform.Windows.ServiceScheduleRegistration.OwnsSchedules(AppContext.BaseDirectory.TrimEnd('\\'));
#endif
            if (!IsBackgroundService && (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()))
                return Platform.Unix.UnixBackgroundService.OwnsSchedules(Environment.ProcessPath);
            return false;
        }
    }

    /// <summary>The macOS and Linux background service: every schedule,
    /// no window, no sign-in entry.</summary>
    internal static void StartBackgroundService()
    {
        IsBackgroundService = true;
        Start();
    }

    internal static void Start()
    {
        if (_loop is not null) return;
        // Due backups start together; the limits decide who waits (U156).
        _loop = new ScheduleLoop(new(StatePath, Plans, RunAsync, Blocked, ScheduleConditions.OnBattery,
            MaxSleep: ScheduleConditions.LongestSleep,
            MaxParallel: () => Models.BackupLimits.Maximum, Metered: ScheduleConditions.Metered,
            History: backup => ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id),
            LongestRun: () => (ServiceLocator.Config.Current.Limits ?? new Models.BackupLimits()).LongestRun,
            // A backup started here and cut short (U312).
            AbandonedRuns: () => DesktopRunMarker.Abandoned(AppPaths.ConfigRoot),
            Claimed: id => DesktopRunMarker.Claim(AppPaths.ConfigRoot, id)));
        TaskSchedulerService.Changed += _loop.Wake;
        // A backup you ran ended: a check may follow it now (U266).
        ServiceLocator.Orchestrator.RunEnded += (_, _) => _loop.Wake();
        ServiceLocator.Orchestrator.ChecksAfterBackupEnded += _ => _loop.Wake();
        // Runs left waiting for the saved passwords start once they are
        // unlocked, not at the next unrelated wake, up to a day later
        // (review, 30 November 2026).
        SecretsStore.StateChanged += _ => _loop.Wake();
        ServiceLocator.Config.Changed += (_, _) => _loop.Wake();
        BackupSettingsGuard.EditorClosed += _loop.Wake;
        DesktopRunMarker.Released += _loop.Wake;
        // This computer became the one that backs up (U306): schedules
        // resume, and the sign-in start is set up as chosen.
        ComputerClaim.Changed += () => { _loop.Wake(); _ = Task.Run(ApplySignInStart); };
#if WINDOWS
        // Power, network and settings changes wake it (U185).
        if (OperatingSystem.IsWindows())
        {
            Platform.Windows.ScheduleSignals.Changed += _loop.Wake;
            Platform.Windows.ScheduleSignals.NetworkChanged += _loop.NetworkChanged;
            Platform.Windows.ScheduleSignals.Start(AppPaths.ConfigRoot);
        }
#endif
        _ = Task.Run(() => _loop.RunAsync(_stop.Token));
        _ = Task.Run(Housekeeping);
    }

    internal static void Stop() => _stop.Cancel();

    /// <summary>The update that stopped the runs is called off (U463).</summary>
    internal static void ResumeStoppedForUpdate() => _loop?.ResumeStoppedForUpdate();

    private static void Housekeeping()
    {
        var log = AppLogger.For(nameof(DesktopSchedule));
        if (IsBackgroundService) return;
        ApplySignInStart();
#if WINDOWS
        if (!OperatingSystem.IsWindows()) return;
        try { Platform.Windows.LegacyUserTasks.RemoveForCurrentUser(); }
        catch (Exception ex) { log.Warning(ex, "Could not remove earlier Windows tasks; they are retried at the next start"); }
        if (ServiceOwnsSchedules)
        {
            var root = AppContext.BaseDirectory.TrimEnd('\\');
            try { Platform.Windows.ServiceScheduleRegistration.StartIfStopped(root); }
            catch (Exception ex) { log.Warning(ex, "Could not start the background service"); }
        }
#endif
    }

    /// <summary>Starts with the computer as chosen; a computer that only
    /// restores (U306) sets nothing up to start.</summary>
    private static void ApplySignInStart()
    {
        if (IsBackgroundService) return;
        try
        {
            var executable = Environment.ProcessPath;
            // The Store edition can't add a sign-in entry yet (U354): Windows
            // keeps a packaged program's registry entries to itself.
            if (string.IsNullOrEmpty(executable) || ComputerClaim.RestoreOnly || StoreEdition.IsPackaged) return;
            var wanted = ServiceLocator.Config.Current.Preferences.StartAtSignIn;
#if DEBUG
            const bool mayAdd = false;
#else
            const bool mayAdd = true;
#endif
            SignInStart.Apply(ServiceLocator.SignInStart, wanted, executable, takeOver: false, mayAdd);
        }
        catch (Exception ex) { AppLogger.For(nameof(DesktopSchedule)).Warning(ex, "Could not update the start-at-sign-in entry"); }
    }

    private static long _remindedAt = long.MinValue;

    internal static IReadOnlyList<SchedulePlan>? Plans()
    {
        if (!ServiceLocator.Config.IsLoaded) return null;
        ServiceLocator.Config.ReadWhatOthersSaved(_stop.Token);
        // Once a day, also when no window is ever opened (U463).
        if (!IsBackgroundService && (_remindedAt == long.MinValue || Environment.TickCount64 - _remindedAt > TimeSpan.FromHours(24).TotalMilliseconds))
        {
            _remindedAt = Environment.TickCount64;
            _ = EarlierComputers.RemindAsync();
        }
        // A frozen copy: settings can change while a run is starting.
        var config = JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(ServiceLocator.Config.Current))!;
        var plans = SchedulePlan.From(config);
        if (IsBackgroundService) return plans;
        // With the service on, the tray app keeps only what the service cannot run.
        return ServiceOwnsSchedules ? plans.Where(p => !ServiceRuns(p.Backup, config)).ToList() : plans;
    }

    /// <summary>A backup the background service runs, so the tray app does
    /// not: every complete backup, network shares included (U171).</summary>
    private static bool ServiceRuns(Backup backup, AppConfig config)
    {
#if WINDOWS
        if (OperatingSystem.IsWindows() && Platform.Windows.ServiceScheduleRegistration.OwnsSchedules(AppContext.BaseDirectory.TrimEnd('\\')))
            return Platform.Windows.SystemServiceRuns.RunsOnItsOwn(backup, config);
#endif
        return true;
    }

    private static string? Blocked(SchedulePlan plan)
    {
        if (ServiceLocator.Orchestrator.IsRunning(plan.Backup.Id)) return "it is already running";
        // Its checks run after the backup, in its own turn: a check planned
        // meanwhile waits for them, then sees whether it is still needed.
        if (ServiceLocator.Orchestrator.ChecksAfterBackupRunning(plan.Backup.Id)) return "its checks after the backup are running";
        // Its settings are open for editing (U362): it waits, and other backups
        // due meanwhile run; it starts once they are saved or closed.
        if (BackupSettingsGuard.EditorOpen(plan.Backup.Id)) return "its settings are open in Edit backup settings";
        if (VaultBlocked() is { } locked) return locked;
        return ScheduleConditions.Blocked(plan, ServiceLocator.Config.Current.Destinations,
            ScheduleConditions.OnBattery, ScheduleConditions.NetworkAvailable, ScheduleConditions.Metered);
    }

    private static int _vaultAlertSent;

    /// <summary>While the saved passwords are locked on this computer (or
    /// can't be opened), scheduled runs wait instead of failing, and one alert asks
    /// to unlock them (U153). The password is never asked by a background run.</summary>
    internal static string? VaultBlocked()
    {
        VaultState state;
        try { state = ServiceLocator.Secrets.Refresh(); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { return null; }
        if (state is VaultState.Unlocked or VaultState.NoVault)
        {
            Interlocked.Exchange(ref _vaultAlertSent, 0);
            return null;
        }
        if (Interlocked.Exchange(ref _vaultAlertSent, 1) == 0)
            _ = ServiceLocator.Notifier.NotifyAsync("Scheduled backups are waiting",
                state == VaultState.Unreadable ? "Backspace can't open your saved passwords. Open Backspace to see what to do."
                : "Your saved passwords are locked on this computer. Open Backspace and enter their password once; scheduled backups then run.",
                NotificationSeverity.Warning);
        return "the saved passwords are locked on this computer";
    }

    /// <summary>Quit stopped this backup before it was done: not you with Stop,
    /// nor Backspace or its service ending (<paramref name="ending"/>).</summary>
    internal static bool CutByQuit(RunRecord? record, CancellationToken quit, CancellationToken ending, string backupId, DateTime startedUtc)
        => quit.IsCancellationRequested && !ending.IsCancellationRequested && !StopsByYou.Marks(backupId, startedUtc)
            && (record is null || record.CutShort || !Models.RunLifecycle.DidItsWork(Models.RunLifecycle.StateOf(record)));

    private static async Task<bool> RunAsync(SchedulePlan plan, CancellationToken ct)
    {
        // The same admission as Quit: a saved pause keeps the run due, and
        // Quit cancels a run that has started.
        if (!new SessionTaskControl().TryBeginUnattended(out var lease)) return false;
        using (lease)
        {
            using var run = CancellationTokenSource.CreateLinkedTokenSource(ct, lease?.Token ?? CancellationToken.None);
            var backup = ServiceLocator.Config.Current.Backups.FirstOrDefault(b => b.Id == plan.Backup.Id);
            if (backup is null) return true;
            // Only the network destinations that waited (U226).
            backup = ScheduledRuns.ForTargets(backup, plan.OnlyTargets);
            if (backup.Targets.Count == 0)
            {
                ScheduleLoop.ReportWaiting([], needsChange: false);
                // Their waiting cleanup goes with them (U414).
                if (plan.CleanupCatchUp) ScheduleLoop.ReportCleanup([], plan.OnlyTargets ?? []);
                return true;
            }
            var began = DateTime.UtcNow;
            var record = plan.Kind switch
            {
                ScheduledTaskKind.Prune => await ServiceLocator.Orchestrator.RunPruneAsync(backup, run.Token).ConfigureAwait(false),
                // One check entry (U179); removed meanwhile, it does not run.
                ScheduledTaskKind.Check => backup.Checks.FirstOrDefault(c => c.Id == plan.Check?.Id) is { } check
                    ? await ServiceLocator.Orchestrator.RunCheckAsync(backup, check, run.Token).ConfigureAwait(false)
                    : null,
                _ => await ServiceLocator.Orchestrator.RunBackupAsync(backup, run.Token, automatic: true).ConfigureAwait(false),
            };
            if (record is not null)
                AppLogger.For(nameof(DesktopSchedule)).Information("Scheduled {Kind} for {Name}: {Status}", plan.Kind, backup.Name, record.Status);
            // Completed: not run again for a condition that began after it (U185).
            if (record is not null && Models.RunLifecycle.DidItsWork(Models.RunLifecycle.StateOf(record)) && !record.CutShort) ScheduleLoop.ReportCompleted();
            // Stopped for an update: resumed after it, like a run Quit cut short (U322).
            if (record is not null && Models.RunLifecycle.StateOf(record) == Models.RunState.Interrupted) ScheduleLoop.ReportInterrupted();
            else if (plan.Kind == ScheduledTaskKind.Backup && CutByQuit(record, lease?.Token ?? default, ct, backup.Id, began)) ScheduleLoop.ReportQuit();
            // Network destinations it left waiting run once the network allows (U226).
            ScheduledRuns.ReportWaiting(record);
        }
        return true;
    }
}
