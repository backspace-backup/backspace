using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32.TaskScheduler;

namespace Backspace.Services.Platform.Windows;

/// <summary>
/// Brings the background service back when Windows removed it (U434). Windows'
/// yearly upgrade leaves out every service whose program is inside a person's
/// own folder (C:\Users\…), where a portable Backspace usually is, and keeps
/// the ones in Program Files. The owner, 23 December 2026: "Windows should NOT
/// remove backspace's service", and nobody should have to notice or approve
/// again. So the service registers one Windows task, as Windows' own account:
/// a minute after each start of Windows, and when Backspace opens and misses
/// its service, it registers the service again exactly as it was approved.
/// When the service is there it ends at once.
///
/// <para>The task holds the service's record (owner, folder, engines), because
/// Windows removes that together with the service. Only administrators can
/// change it; the owner may run it, as they may start the service. It is
/// registered by the service itself, so copies set up before it existed get it
/// without another approval, and it is removed with the service.</para>
///
/// <para>It never outlives Backspace for long (owner, 24 December 2026: tasks
/// "always tend to remain after you remove software"): it ends after
/// <see cref="Lasts"/>, when Windows deletes it by itself. The running service
/// moves that date forward, so only a Backspace that is gone lets it pass.</para>
/// </summary>
internal static class SystemServiceKeeper
{
    internal const string Argument = "--system-service-return";

    /// <summary>How long Windows keeps the task after the service last renewed
    /// it, and how much of that is left when the service renews it: about one
    /// change a month.</summary>
    internal static readonly TimeSpan Lasts = TimeSpan.FromDays(60), RenewWithin = TimeSpan.FromDays(30);

    private static Serilog.ILogger Log => AppLogger.For(nameof(SystemServiceKeeper));

    internal static string TaskName(string ownerSid) => "Backspace background service (" + SystemService.NameFor(ownerSid) + ")";

    internal static string Arguments(SystemService.Registration service)
    {
        var engines = service.EngineRoot.Length == 0 ? "" : ServiceInstallationSecurity.CanonicalLocalPath(service.EngineRoot);
        if (engines.Contains('"') || !Guid.TryParseExact(service.MigrationId, "N", out _))
            throw new SecurityException("The background service's record can't be kept.");
        // A drive's own "D:\" would escape the closing quote.
        return $"{Argument} {service.OwnerSid} {service.MigrationId} \"{(engines.EndsWith('\\') ? engines + "\\" : engines)}\"";
    }

    internal static TaskDefinition Define(TaskService scheduler, SystemService.Registration service, DateTime ends)
    {
        var task = scheduler.NewTask();
        task.RegistrationInfo.Author = "Backspace";
        task.RegistrationInfo.Description = "Brings Backspace's background service back if a Windows upgrade removed it. Turning administrator access off in Backspace removes this task, and Windows deletes it by itself once Backspace has not run for 60 days.";
        task.Principal.UserId = "SYSTEM";
        task.Principal.LogonType = TaskLogonType.ServiceAccount;
        task.Triggers.Add(new BootTrigger { Delay = TimeSpan.FromMinutes(1), EndBoundary = ends });
        task.Actions.Add(new ExecAction(service.Executable, Arguments(service), service.Installation));
        // One second is the library's word for "at once"; zero would mean never.
        task.Settings.DeleteExpiredTaskAfter = TimeSpan.FromSeconds(1);
        task.Settings.DisallowStartIfOnBatteries = false;
        task.Settings.StopIfGoingOnBatteries = false;
        task.Settings.StartWhenAvailable = true;
        task.Settings.MultipleInstances = TaskInstancesPolicy.IgnoreNew;
        task.Settings.ExecutionTimeLimit = TimeSpan.FromMinutes(5);
        return task;
    }

    /// <summary>The task has no end (as 1.26.1 registered it), or it is near.</summary>
    internal static bool NeedsRenewal(TaskDefinition task, DateTime now)
    {
        if (task.Settings.DeleteExpiredTaskAfter == TimeSpan.Zero) return true;
        foreach (var trigger in task.Triggers)
            if (trigger.EndBoundary == DateTime.MaxValue || trigger.EndBoundary < now + RenewWithin) return true;
        return false;
    }

    /// <summary>Run by the service, which is Windows' own account: registers
    /// the task, corrects it after a move, or moves its end forward. Someone's
    /// choice to disable it is left.</summary>
    internal static void Keep(string serviceName)
    {
        if (SystemService.Read(serviceName, null) is not { Activated: true } service) return;
        using var scheduler = new TaskService();
        var name = TaskName(service.OwnerSid);
        using var definition = Define(scheduler, service, DateTime.Now + Lasts);
        using (var existing = scheduler.GetTask("\\" + name))
            if (existing is not null)
            {
                using var registeredBefore = existing.Definition;
                if (Runs(registeredBefore, service.Executable, Arguments(service)) && !NeedsRenewal(registeredBefore, DateTime.Now)) return;
                definition.Settings.Enabled = existing.Enabled;
            }
        // As the service's own rights: Windows and administrators everything,
        // the owner may see it and run it.
        using var registered = scheduler.RootFolder.RegisterTaskDefinition(name, definition, TaskCreation.CreateOrUpdate, "SYSTEM", null,
            TaskLogonType.ServiceAccount, $"D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;GRGX;;;{service.OwnerSid})");
        Log.Information("If a Windows upgrade removes the background service, the task {Task} brings it back; without Backspace, Windows deletes it after {Ends:yyyy-MM-dd}", name, DateTime.Now + Lasts);
    }

    // A task hands out the same definition each time: whoever asked for it
    // disposes it, once, when done with it.
    private static bool Runs(TaskDefinition definition, string executable, string? arguments)
        => definition.Actions.Count == 1 && definition.Actions[0] is ExecAction action
            && string.Equals(action.Path?.Trim('"'), executable, StringComparison.OrdinalIgnoreCase)
            && (arguments is null || string.Equals(action.Arguments, arguments, StringComparison.OrdinalIgnoreCase));

    /// <summary>This account's task for this copy is there, whatever became of
    /// the service.</summary>
    internal static bool IsKept(string installation)
    {
        try
        {
            using var scheduler = new TaskService();
            using var task = scheduler.GetTask("\\" + TaskName(SystemService.CurrentOwnerSid()));
            using var definition = task?.Definition;
            return definition is not null && Runs(definition, Path.Combine(installation, "Backspace.exe"), null);
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Not worth failing a removal for: Windows deletes it by itself.
            Log.Warning(ex, "Could not tell whether the task that brings the background service back is there");
            return false;
        }
    }

    /// <summary>With administrator approval, before the service is removed:
    /// left behind, the task would bring back what the person turned off. A
    /// failure therefore stops the removal.</summary>
    internal static void Forget(string ownerSid)
    {
        using var scheduler = new TaskService();
        scheduler.RootFolder.DeleteTask(TaskName(ownerSid), exceptionOnNotExists: false);
    }

    /// <summary>The task's own command, as Windows' own account.</summary>
    internal static int Return(string installation, string ownerSid, string migrationId, string engineRoot)
    {
        if (!Guid.TryParseExact(migrationId, "N", out _)) return 2;
        return SystemService.BringBack(installation, ownerSid, migrationId, engineRoot) ? 0 : 1;
    }

    private static readonly object Gate = new();
    private static DateTime _lastTry;

    /// <summary>Run by the owner's Backspace when its service is missing: has
    /// the task bring it back, without a prompt. False when there is no such
    /// task for this copy or it did not work; Backspace then asks for approval.</summary>
    internal static bool BringBack(string installation, TimeSpan? limit = null)
    {
        lock (Gate)
        {
            if (SystemService.ForCurrentUser() is not null) return true;
            // It failed a moment ago: don't keep every look at the state waiting.
            if (DateTime.UtcNow - _lastTry < TimeSpan.FromMinutes(5)) return false;
            try
            {
                var owner = SystemService.CurrentOwnerSid();
                using var scheduler = new TaskService();
                using var task = scheduler.GetTask("\\" + TaskName(owner));
                if (task is not { Enabled: true }) return false;
                using var definition = task.Definition;
                if (!Runs(definition, Path.Combine(installation, "Backspace.exe"), null)) return false;
                _lastTry = DateTime.UtcNow;
                Log.Warning("The background service is gone, although Backspace did not remove it. Bringing it back");
                using (task.Run()) { }
                for (var waited = Stopwatch.StartNew(); waited.Elapsed < (limit ?? TimeSpan.FromSeconds(60)); Thread.Sleep(250))
                    if (SystemService.ForCurrentUser() is { Activated: true })
                    {
                        Log.Information("The background service is back; no approval was needed");
                        _lastTry = default;
                        return true;
                    }
                Log.Warning("The background service did not come back; Backspace asks for approval instead");
            }
            catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException or ArgumentException)
            { Log.Warning(ex, "The background service could not be brought back; Backspace asks for approval instead"); }
            return false;
        }
    }
}
