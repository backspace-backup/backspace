using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.Cryptography;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;

namespace Backspace.Services.Platform.Windows;

/// <summary>
/// The version-3 background service (U100): Windows' own account, one per
/// Windows account. It runs the owner's saved settings as they are (no
/// separate approval), keeps the schedule, opens the portable vault with its
/// own key copy (U153), and runs each backup in a worker process. Quit stops it;
/// it starts again at the next sign-in, restart or Windows start
/// (<see cref="SystemServiceLifetime"/>).
///
/// <para>Several workers run at once (U156): one per backup, up to
/// <see cref="MaxWorkers"/>. How many actually back up together is decided in
/// the workers by "Backups at once per destination" and "in total"
/// (<see cref="RepositoryAccess"/>); a worker waiting for its turn reports
/// "Queued: …" through its activity. Before, the service ran one worker at a
/// time and a second Run now waited, unreported, while its card said
/// "Running…" (local_c and local_d, 7 November 2026).</para>
/// </summary>
internal sealed class SystemBackupService : ServiceBase
{
    /// <summary>Workers at once; a start beyond it is answered "busy".</summary>
    internal const int MaxWorkers = BackupLimits.Maximum;

    private readonly SystemService.Registration _registration;
    private readonly ServiceWorkerBinding _binding;
    private readonly string _installation;
    private readonly CancellationTokenSource _stop = new();
    /// <summary>The schedule, woken when a run ends (U266: a check after the backup).</summary>
    private ScheduleLoop? _schedule;
    /// <summary>Guards the runs in memory. Never held for file work: a file
    /// Dropbox holds for a minute then delayed every request of the window,
    /// its activity and Stop included (review, 2 December 2026).</summary>
    private readonly object _gate = new();
    /// <summary>Serializes the run records and receipts on disk, outside <see cref="_gate"/>.
    /// Taken after <see cref="_gate"/> only when the service stops.</summary>
    private readonly object _files = new();
    // Vault keys being accepted, one after the other: no run starts meanwhile.
    private int _unlocking;
    private readonly object _keys = new();
    private readonly ServiceSizeMeasurements _measurements;
    private readonly ServiceRunRecovery _recovery;
    private Task? _lifetime, _keeping;
    /// <summary>What <see cref="ServeAsync()"/> is doing, for the log when a stop waits for it.</summary>
    private volatile string _step = "starting";
    /// <summary>How long a stop waits for the service's own loops, once its
    /// workers have ended. Normally they end within a moment.</summary>
    internal static readonly TimeSpan LoopsEndWithin = TimeSpan.FromSeconds(20);
    // Each worker's run, and the last finished run of each backup, by run id.
    private readonly Dictionary<string, WorkerRun> _runs = new(StringComparer.Ordinal);
    private WorkerRun? _latest;
    private IReadOnlyList<Destination> _scheduleDestinations = [];
    private TimeSpan _longestRun = TimeSpan.FromDays(BackupLimits.DefaultLongestRunDays);
    private bool _unreadableSettingsLogged;
    // Started for the owner's command after Quit (U180).
    private volatile bool _commandOnly;

    /// <summary>One worker's run, as the activity and the run pipe report it.</summary>
    private sealed class WorkerRun(string runId)
    {
        internal string RunId { get; } = runId;
        internal string? BackupId, Operation, SavedHistoryId;
        /// <summary>Where the run is (U431): moved only by <see cref="Move"/>, under <see cref="_gate"/>.</summary>
        internal ServiceRunPhase Phase { get; private set; } = ServiceRunPhase.Idle;
        internal string State => ServiceRunPhases.Name(Phase);

        /// <summary>Moves the run to <paramref name="next"/>, unless its
        /// lifecycle forbids it (an ended run ending again, or starting
        /// again): that move is refused and logged, and the run keeps its phase.</summary>
        internal bool Move(ServiceRunPhase next)
        {
            if (ServiceRunPhases.Refusal(Phase, next) is { } refused)
            {
                AppLogger.For<SystemBackupService>().Warning("Run {RunId} of {BackupId} was not moved: {Refusal}", RunId, BackupId, refused);
                return false;
            }
            Phase = next;
            return true;
        }
        internal int? Result;
        internal DateTime? StartedUtc;
        internal ServiceActivity.Progress? Progress;
        internal ServiceRunAuthorization.AuthorizedRun? Approved;
        internal Process? Worker;
        internal TaskCompletionSource? Exited;
        /// <summary>Its slot is taken while its records are written and its worker starts.</summary>
        internal bool Starting;
        internal bool Active => Worker is not null;
        internal bool HoldsSlot => Active || Starting;
    }

    internal SystemBackupService(SystemService.Registration registration)
    {
        _registration = registration;
        _binding = registration.Binding;
        _measurements = new(_binding.DataDirectory);
        _installation = registration.Installation;
        Directory.CreateDirectory(_binding.DataDirectory);
        _recovery = new(_binding.DataDirectory, new LogStore(Path.Combine(_binding.DataDirectory, "logs", "engine")), new(_binding.DataDirectory));
        ServiceName = registration.ServiceName;
        CanStop = true; CanShutdown = true; AutoLog = false;
    }

    internal static int RunInstalled(string serviceName)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User?.Value != SystemService.LocalSystemSid || Environment.UserInteractive)
            throw new SecurityException("This command can run only as the installed Windows service.");
        var registration = SystemService.Read(serviceName, null)
            ?? throw new SecurityException("The background service record is missing.");
        var here = AppContext.BaseDirectory.TrimEnd('\\');
        if (!SystemService.SamePath(registration.Installation, here))
            throw new SecurityException("The background service record belongs to another copy of Backspace.");
        // Workers inherit these: they find their service, and the owner's
        // engines (Windows' own account has a different AppData folder).
        Environment.SetEnvironmentVariable(ServiceWorkerBinding.ServiceNameVariable, serviceName);
        if (registration.EngineRoot.Length > 0)
        {
            Environment.SetEnvironmentVariable("BACKSPACE_ENGINE_ROOT", registration.EngineRoot);
            // The owner's %LOCALAPPDATA%\Backspace: the engine's working files
            // and the service's copy of the vault key live there, on this
            // computer, not in the synced portable folder (U153).
            Environment.SetEnvironmentVariable(EngineWorkPaths.MachineRootVariable,
                Path.GetDirectoryName(registration.EngineRoot.TrimEnd('\\')));
        }
        using var service = new SystemBackupService(registration);
        Run(service);
        return service.ExitCode;
    }

    protected override void OnStart(string[] args)
    {
        Environment.SetEnvironmentVariable("BACKSPACE_CONFIG_ROOT", _binding.DataDirectory);
        Environment.SetEnvironmentVariable("BACKSPACE_NO_UPDATE_CHECK", "1");
        Environment.CurrentDirectory = _binding.DataDirectory;
        AppLogger.Initialize(new LoggingSettings());
        var log = AppLogger.For<SystemBackupService>();
        _ = Task.Run(() => HonorDroppedStop(log));
        // Started by Windows while the owner had quit Backspace (a sign-in or
        // sign-out trigger): stay stopped until that sign-in session ends, or
        // the next restart or Windows start.
        var mode = SystemServiceLifetime.ModeFor(
            SystemServiceLifetime.StaysQuit(_binding.DataDirectory, out var reason, () => RequestAdditionalTime(2000)), args);
        if (mode == SystemServiceLifetime.StartMode.StayStopped)
        {
            log.Information("Staying stopped: {Reason}", reason);
            // While quit, only signing in or out and a start of Windows start it (U261).
            try { SystemServiceTriggers.SetForOwnService(_binding.ServiceName, on: false); }
            catch (Exception ex) { log.Warning(ex, "Could not pause the service's start triggers"); }
            ExitCode = 0;
            _ = Task.Run(() => WaitForSignOutAsync(log, args));
            return;
        }
        Serve(log, mode, reason);
    }

    /// <summary>A stop sent while the service was starting is carried out
    /// once it has (<see cref="SystemService.StopWasDropped(string, CancellationToken)"/>, U434).</summary>
    private void HonorDroppedStop(Serilog.ILogger log)
    {
        try
        {
            if (!SystemService.StopWasDropped(ServiceName, _stop.Token)) return;
            log.Information("Told to stop while it was still starting: stopping now");
            Stop();
        }
        catch (Win32Exception ex) { log.Warning(ex, "Could not tell whether a stop arrived while the service was starting"); }
    }

    /// <summary>How long a start while quit waits for the sign-in session that
    /// quit to end: Windows starts it as that session begins to sign out.</summary>
    internal static readonly TimeSpan SignOutWait = TimeSpan.FromSeconds(60), SignOutPoll = TimeSpan.FromSeconds(2);

    /// <summary>Started while the owner's Quit holds, at a sign-in or sign-out
    /// (U261): signing out ends a Quit, so schedules run while nobody is
    /// signed in (B023, owner 13 October 2026), but the session is still
    /// ending when Windows starts the service. It waits up to
    /// <see cref="SignOutWait"/> for that, then stops.</summary>
    private async Task WaitForSignOutAsync(Serilog.ILogger log, string[] args)
    {
        try
        {
            for (var waited = TimeSpan.Zero; waited < SignOutWait; waited += SignOutPoll)
            {
                await Task.Delay(SignOutPoll, _stop.Token).ConfigureAwait(false);
                if (!SystemServiceLifetime.StaysQuit(_binding.DataDirectory, out var reason))
                {
                    Serve(log, SystemServiceLifetime.ModeFor(false, args), reason);
                    return;
                }
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { log.Warning(ex, "Could not tell whether the sign-in session that quit Backspace has ended"); }
        Stop();
    }

    private void Serve(Serilog.ILogger log, SystemServiceLifetime.StartMode mode, string reason)
    {
        // The owner's command line after Quit (U180): that command only.
        _commandOnly = mode == SystemServiceLifetime.StartMode.CommandOnly;
        if (_commandOnly) log.Information("Started for the owner's command only; scheduled backups stay stopped ({Reason})", reason);
        else log.Information("The background service started ({Reason})", reason);
        // Windows may start it again after a shutdown with Fast Startup (U100, U261).
        try { SystemServiceTriggers.SetForOwnService(_binding.ServiceName, on: true); }
        catch (Exception ex) { log.Warning(ex, "Could not restore the service's start triggers"); }
        // Windows' own account may read every file; these let its engines
        // open files whatever their permissions, as backup programs do.
        try { ServiceWorkerPrivileges.EnableExistingBackupRights(); }
        catch (Win32Exception ex) { log.Warning(ex, "Backup rights could not be enabled; files only Windows may read are skipped"); }
        RestoreSavedStatus();
        _keeping = Task.Run(KeepAfterUpgradesDailyAsync);
        _lifetime = Task.Run(ServeAsync);
    }

    /// <summary>Has Windows bring this service back should an upgrade remove
    /// it (U434). Backups don't depend on it.</summary>
    private void KeepAfterUpgrades()
    {
        if (_stop.IsCancellationRequested) return; // perhaps being removed
        try { SystemServiceKeeper.Keep(_binding.ServiceName); }
        catch (Exception ex) { AppLogger.For<SystemBackupService>().Warning(ex, "Windows did not accept the task that brings the background service back after an upgrade"); }
    }

    /// <summary>Once a day too: Windows deletes the task when its end passes,
    /// which it must not while Backspace is in use.</summary>
    private async Task KeepAfterUpgradesDailyAsync()
    {
        try
        {
            for (; ; await Task.Delay(TimeSpan.FromDays(1), _stop.Token).ConfigureAwait(false)) KeepAfterUpgrades();
        }
        catch (OperationCanceledException) { }
    }

    private static DateTime WindowsStartedUtc() => DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);

    /// <summary>Why a run found unfinished at startup ended, in words: on
    /// 4 November 2026 the PC went down during a backup and the notification
    /// said only "The background worker stopped unexpectedly". A backup that
    /// resumes by itself is recorded as interrupted, without a notification
    /// (U131: the owner asked not to be bothered when nothing is needed).</summary>
    internal static string? InterruptionReason(DateTime runStartedUtc, DateTime windowsStartedUtc, bool resumes = false)
        => (windowsStartedUtc > runStartedUtc, resumes) switch
        {
            (true, true) => "Interrupted: the computer restarted, shut down or lost power during this backup. It resumes by itself; what it had already stored is kept.",
            (false, true) => "Interrupted: Backspace's background service stopped during this backup. It resumes by itself; what it had already stored is kept.",
            (true, false) => "The computer restarted, shut down or lost power during this backup, so it didn't finish. What it had already stored is kept: the next run doesn't send it again.",
            _ => null,
        };

    private string SchedulePath => Path.Combine(_binding.DataDirectory, "schedule-state.json");

    /// <summary>Marks a backup cut short so the schedule resumes it.</summary>
    private bool ResumeLater(string? backupId, RunKind kind, bool stopped)
    {
        if (kind != RunKind.Backup || backupId is null) return false;
        try
        {
            // Automatic backups off or snoozed: the schedule would pass over
            // it, so the window resumes it as a run you queued (U316).
            if (OffSchedule(backupId))
            {
                var root = ServicePortableLayout.Config(_installation);
                if (!stopped && DesktopRunMarker.WasResuming(root, backupId)) return false;
                DesktopRunMarker.Abandon(root, backupId);
                return true;
            }
            return ScheduleState.MarkCutShort(SchedulePath, backupId, stopped);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.For<SystemBackupService>().Warning(ex, "A backup cut short could not be marked to resume");
            return false;
        }
    }

    /// <summary>The saved backup has automatic backups off or snoozed; false
    /// when the settings can't be read (the schedule then decides, as before).</summary>
    private bool OffSchedule(string backupId)
    {
        try
        {
            return ServiceConfigurationComparison.ReadDesktop(_installation).Backups.FirstOrDefault(b => b.Id == backupId) is { } backup
                && !ScheduleLoop.ResumesOnSchedule(backup, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Workers found unfinished at startup (a crash, a power loss,
    /// Windows shutting down) are recorded as interrupted, each once.</summary>
    private void RestoreSavedStatus()
    {
        try
        {
            foreach (var retained in _recovery.All().Where(c => !c.Complete))
            {
                var run = new WorkerRun(retained.HostRunId)
                {
                    BackupId = retained.BackupId, Operation = retained.Kind.ToString().ToLowerInvariant(), StartedUtc = retained.StartedUtc,
                };
                var resumes = !retained.StopRequested && ResumeLater(retained.BackupId, retained.Kind, stopped: false);
                var outcome = _recovery.Recover(retained.HostRunId, InterruptionReason(retained.StartedUtc, WindowsStartedUtc(), resumes), resumes);
                run.Move(outcome?.Status == BackupRunStatus.Success ? ServiceRunPhase.Completed : ServiceRunPhase.Interrupted);
                Touched();
                run.Result = run.Phase == ServiceRunPhase.Completed ? 0 : 4;
                if (outcome is not null) run.Progress = new(retained.BackupId, 0, "", [], [], ServiceActivity.Metadata(outcome), LogRunId: outcome.Id);
                Remember(run);
                SaveStatus(run);
            }
            _recovery.ForgetCompleted();
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or KeyNotFoundException or UnauthorizedAccessException)
        { AppLogger.For<SystemBackupService>().Warning(ex, "The previous runs' status could not be read"); }
    }

    private async Task ServeAsync()
    {
        _step = "removing unused libraries";
        NativeLibraryCopies.RemoveUnused();
        _step = "naming its pipes";
        // New pipe names for this start, before any pipe exists (U152).
        // Waited out here, not in OnStart, if another program holds the file.
        try { BackupServicePipe.RenamePipes(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { AppLogger.For<SystemBackupService>().Warning(ex, "The pipe names could not be renewed; the earlier ones are used"); }
        try
        {
            // No credential or hand-over pipe (U153): the service opens the
            // portable vault itself with its own key copy, which the owner's
            // app sends over the runs pipe ("unlock").
            _step = "opening its command pipes";
            var commands = ServeCommandsAsync();
            // No history or transcript pipe (U138, 6 November 2026): the
            // desktop reads this service's history and logs from the portable
            // folder, where they inherit its permissions.
            _step = "opening its notification pipe";
            var notifications = new ServiceNotificationProtocol(new(_binding.DataDirectory)).ServeAsync(_binding, _stop.Token);
            _step = "opening its shadow copy pipe";
            // One shadow copy for the backups that start together (U382).
            _ = new SharedShadowCopies(SharedShadowCopies.HolderMaker(Path.Combine(_installation, "Backspace.exe")))
                .ServeAsync(_binding.ServiceName, _binding.ServiceSid, _stop.Token);
            _step = "starting the schedule";
            var schedule = _commandOnly ? CommandOnlyAsync() : ScheduleAsync();
            _step = "serving";
            var ended = await Task.WhenAny(commands, notifications, schedule).ConfigureAwait(false);
            await ended.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            // Never record request or credential payloads.
            AppLogger.For<SystemBackupService>().Error(ex, "The background service stopped unexpectedly");
            ExitCode = 1066;
            _stop.Cancel();
            _ = Task.Run(Stop);
        }
    }

    // Due plans start together (U156); the limits decide who waits.
    private Task ScheduleAsync()
    {
        var loop = new ScheduleLoop(new(Path.Combine(_binding.DataDirectory, "schedule-state.json"),
            SchedulePlans, RunScheduledAsync, plan => ScheduleConditions.Blocked(plan, _scheduleDestinations,
                ScheduleConditions.OnBattery, ScheduleConditions.NetworkAvailable, ScheduleConditions.Metered), ScheduleConditions.OnBattery,
            MaxSleep: ScheduleConditions.LongestSleep, MaxParallel: () => MaxWorkers, Metered: ScheduleConditions.Metered,
            History: RunHistory, LongestRun: () => _longestRun,
            // A backup the window ran itself and that was cut short (U312).
            AbandonedRuns: () => DesktopRunMarker.Abandoned(ServicePortableLayout.Config(_installation)),
            Claimed: id => DesktopRunMarker.Claim(ServicePortableLayout.Config(_installation), id)));
        _schedule = loop;
        // Power, network, and the window's settings and Quit state changing
        // wake it (U185); otherwise it sleeps until the next due time.
        ScheduleSignals.Changed += loop.Wake;
        ScheduleSignals.NetworkChanged += loop.NetworkChanged;
        _step = "listening for power, network and settings changes";
        ScheduleSignals.Start(ServicePortableLayout.Config(_installation));
        SendWaitingPings();
        _step = "looking at the schedule";
        return loop.RunAsync(_stop.Token);
    }

    /// <summary>Started for the owner's command after Quit (U180): no schedule.
    /// Stops once the command's runs are over and nothing ran for a moment.
    /// Opening Backspace meanwhile ends the Quit: the schedule then starts.</summary>
    private async Task CommandOnlyAsync()
    {
        var started = DateTime.UtcNow;
        DateTime? lastActive = null;
        while (!_stop.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), _stop.Token).ConfigureAwait(false);
            bool active;
            lock (_gate) active = AnyActive;
            if (active) { lastActive = DateTime.UtcNow; continue; }
            if (!SystemServiceLifetime.CommandDone(started, lastActive, active, DateTime.UtcNow)) continue;
            if (!SystemServiceLifetime.StaysQuit(_binding.DataDirectory, out var reason))
            {
                AppLogger.For<SystemBackupService>().Information("The Quit ended ({Reason}); scheduled backups start again", reason);
                _commandOnly = false;
                await ScheduleAsync().ConfigureAwait(false);
                return;
            }
            AppLogger.For<SystemBackupService>().Information("The owner's command is done; stopping again, as Backspace was quit");
            _ = Task.Run(Stop);
            return;
        }
    }

    /// <summary>The owner's app sends the vault key (U153). Accepted only when
    /// it opens the portable vault; the service then keeps its own copy and,
    /// the first time, counts as set up. Also while it backs up or checks: a
    /// worker already going has opened its vault. Refused then, the key of a
    /// vault made during a long backup never came, and every backup after it
    /// failed as "locked" until Backspace was started again (review,
    /// 30 December 2026, U463).</summary>
    internal byte[] Unlock(ServiceHostRequest request)
    {
        lock (_gate) _unlocking++;
        byte[]? key = null;
        Monitor.Enter(_keys);
        try
        {
            key = request.Key is null ? null : Convert.FromBase64String(request.Key);
            var error = ServiceVaultUnlock.Accept(_installation, EngineWorkPaths.MachineRoot, request.VaultId, key);
            if (error is not null)
            {
                AppLogger.For<SystemBackupService>().Information("The vault key was not accepted: {Reason}", error);
                return Reply(error);
            }
            if (SystemService.Read(_binding.ServiceName, _binding.OwnerSid)?.Activated != true)
            {
                SystemService.MarkActivated(_binding.ServiceName);
                AppLogger.For<SystemBackupService>().Information("The background service has the vault key; it is set up");
                KeepAfterUpgrades();
            }
            lock (_gate) return Reply(null);
        }
        finally
        {
            Monitor.Exit(_keys);
            if (key is not null) CryptographicOperations.ZeroMemory(key);
            lock (_gate) _unlocking--;
            // A start answered "busy" meanwhile asks again, and the schedule.
            Touched();
            _schedule?.Wake();
        }
    }

    /// <summary>Clients connected at once (U224, owner, 12 November 2026:
    /// errors on local_c and local_d). With one, a Stop waited behind each
    /// running backup's status checks and the app's own, and gave up after
    /// a few seconds: "The background stop request could not be confirmed".
    /// Status requests are answered from memory, side by side. Every backup you
    /// started, running or queued, holds one while the window follows it: with
    /// six, starting seven at once stopped one that was going well and left
    /// Stop unanswered (review, 30 December 2026, U463). A free one costs a
    /// few kilobytes.</summary>
    internal const int CommandInstances = 64;

    private async Task ServeCommandsAsync()
    {
        var name = _binding.ServiceName + "-runs";
        // The first instance claims the name; the others join it.
        var listeners = new List<System.IO.Pipes.NamedPipeServerStream>();
        try
        {
            for (var i = 0; i < CommandInstances; i++)
                listeners.Add(BackupServicePipe.CreateListener(name, _binding.ServiceSid, _binding.OwnerSid, first: i == 0, instances: CommandInstances));
            await Task.WhenAll(Enumerable.Range(0, listeners.Count).Select(i => ServeAsync(listeners, i, name))).ConfigureAwait(false);
        }
        finally { foreach (var listener in listeners) listener.Dispose(); }
    }

    private async Task ServeAsync(List<System.IO.Pipes.NamedPipeServerStream> listeners, int index, string name)
    {
        var listener = listeners[index];
        while (!_stop.IsCancellationRequested)
        {
            try { await listener.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (IOException)
            {
                // A client gone before it was accepted leaves this instance
                // unusable: replace it after a pause, never a busy loop
                // (review, 30 November 2026).
                listener.Dispose();
                while (true)
                {
                    try { await Task.Delay(100, _stop.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                    try
                    {
                        listener = listeners[index] = BackupServicePipe.CreateListener(name, _binding.ServiceSid, _binding.OwnerSid, first: false, instances: CommandInstances);
                        break;
                    }
                    catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException)
                    {
                        AppLogger.For<SystemBackupService>().Warning(ex, "A command pipe instance could not be replaced yet; trying again");
                        try { await Task.Delay(TimeSpan.FromSeconds(5), _stop.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                    }
                }
                continue;
            }
            byte[]? request = null;
            try
            {
                request = await BackupServicePipe.ReadMessageAsync(listener, TimeSpan.FromSeconds(10), _stop.Token).ConfigureAwait(false);
                // A revision's files (U405): several messages, from a worker.
                if (Listing(request) is { } listing)
                {
                    await RelayListingAsync(listing, listener, _stop.Token).ConfigureAwait(false);
                    continue;
                }
                // Each connection is answered on its own; the run list has its
                // own short lock, and no file is read while holding it (U224).
                // "activity-wait" is answered when something changes.
                var waiting = ActivityWait(request);
                if (waiting is not null) WindowExitWatch.Follow(listener);
                var reply = waiting is { } wait
                    ? await WaitForActivityAsync(wait.Known, wait.StateOnly, listener, _stop.Token).ConfigureAwait(false)
                    : Dispatch(request);
                await BackupServicePipe.SendResponseAsync(listener, reply, TimeSpan.FromSeconds(10), _stop.Token).ConfigureAwait(false);
            }
            // A bad message (InvalidDataException) took this listener away
            // for good, and the service with the last one (review, 30 November 2026).
            catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException
                or InvalidDataException or System.TimeoutException) { }
            finally
            {
                if (request is not null) CryptographicOperations.ZeroMemory(request);
                try { listener.Disconnect(); } catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
            }
        }
    }

    /// <summary>The revision a well-formed "list" request names; null for any
    /// other request, which <see cref="Dispatch"/> answers or refuses.</summary>
    private static ServiceListing.Request? Listing(byte[] bytes)
    {
        try { return ServiceHostRequest.Parse(bytes) is { Command: "list" } request ? ServiceHostRequest.ListingOf(request) : null; }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException) { return null; }
    }

    private int _listings;

    /// <summary>Lists a revision for the window (U405) in a worker, which reads
    /// it with the service's own engine cache, and passes its frames on. Two
    /// at a time: each loads the repository's index. A window gone is noticed
    /// at the next frame, and its worker is stopped.</summary>
    private async Task RelayListingAsync(ServiceListing.Request listing, Stream window, CancellationToken token)
    {
        if (Interlocked.Increment(ref _listings) > 2)
        {
            Interlocked.Decrement(ref _listings);
            await BackupServicePipe.SendResponseAsync(window, ServiceListing.Failed("The background service is already listing two revisions."),
                TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
            return;
        }
        Process? worker = null;
        try
        {
            var start = new ProcessStartInfo(Path.Combine(_installation, "Backspace.exe")) { UseShellExecute = false, CreateNoWindow = true,
                WorkingDirectory = _binding.DataDirectory, RedirectStandardInput = true, RedirectStandardOutput = true };
            start.Environment["BACKSPACE_DEBUG"] = "0";
            foreach (var argument in new[] { "--service-worker-list", listing.BackupId, listing.SourcePath, listing.DestinationId, listing.StorageName, listing.SnapshotId })
                start.ArgumentList.Add(argument);
            worker = Process.Start(start) ?? throw new IOException("The listing worker could not start.");
            if (!KillOnExitJobObject.TryAssign(worker)) throw new IOException("The worker lifetime could not be protected.");
            worker.StandardInput.WriteLine("start"); worker.StandardInput.Flush();
            var output = worker.StandardOutput.BaseStream;
            while (true)
            {
                byte[] frame;
                // Silent while restic loads the repository's index: no time limit.
                try { frame = await BackupServicePipe.ReadMessageAsync(output, Timeout.InfiniteTimeSpan, token).ConfigureAwait(false); }
                catch (EndOfStreamException)
                {
                    frame = ServiceListing.Failed("The listing worker ended without a list.");
                }
                if (frame.AsSpan().StartsWith("{\"end\":true"u8))
                {
                    await BackupServicePipe.SendResponseAsync(window, frame, TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
                    return;
                }
                await BackupServicePipe.WriteMessageAsync(window, frame, TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            AppLogger.For<SystemBackupService>().Warning(ex, "A revision could not be listed for the window");
            try { await BackupServicePipe.SendResponseAsync(window, ServiceListing.Failed(ex.Message), TimeSpan.FromSeconds(10), token).ConfigureAwait(false); }
            catch (Exception) { /* the window went away */ }
        }
        finally
        {
            Interlocked.Decrement(ref _listings);
            if (worker is not null)
            {
                try { if (!worker.HasExited) worker.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
                worker.Dispose();
            }
        }
    }

    private byte[] Dispatch(byte[] bytes)
    {
        try { return DispatchCore(bytes); }
        catch (Exception ex) when (ex is JsonException or ArgumentException or SecurityException
            or InvalidDataException or IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException
            or NotSupportedException)
        {
            // Only Backspace talks to this pipe: a refusal is a bug to see (U246).
            AppLogger.For<SystemBackupService>().Warning("Refused a request: {Reason}", ex.Message);
            return Reply("request-rejected");
        }
    }

    private bool AnyActive => _runs.Values.Any(r => r.HoldsSlot);
    private WorkerRun? ActiveRun(string? runId) => runId is not null && _runs.TryGetValue(runId, out var run) && run.Active ? run : null;

    /// <summary>Busy when this backup already runs here, or when
    /// <see cref="MaxWorkers"/> workers do: the caller waits and asks again.</summary>
    private bool Busy(string backupId) => _stop.IsCancellationRequested || _unlocking > 0
        || _runs.Values.Count(r => r.HoldsSlot) >= MaxWorkers
        || _runs.Values.Any(r => r.HoldsSlot && r.BackupId == backupId);

    private byte[] DispatchCore(byte[] bytes)
    {
        var request = ServiceHostRequest.Parse(bytes);
        // A run's state, asked once its activity changed. The run belongs to
        // the service, not to the window or command line that started it: it
        // goes on if they close or crash (U224, owner: "The less we make the
        // service and window tightly coupled, the better"). A finished run's
        // record is a file in the settings folder, which Dropbox may hold for
        // a moment: read it without blocking the other requests.
        if (request.Command == "run-status")
        {
            lock (_gate)
            {
                if (ActiveRun(request.RunId) is { } running) return Reply(null, running);
            }
            return new ServiceRunJournal(_binding.DataDirectory).ReadFinished(request.RunId!) ?? Reply("not-running");
        }
        // Stop: the worker hears it at once; the reason and status files are
        // written after, outside the lock (U224).
        if (request.Command == "cancel")
        {
            WorkerRun? cancelled;
            byte[] reply;
            lock (_gate)
            {
                cancelled = ActiveRun(request.RunId);
                if (cancelled is null) return Reply("not-running");
                // Only someone pressing Stop sends this request (U242).
                cancelled.Worker!.StandardInput.WriteLine("stop-by-you"); cancelled.Worker.StandardInput.Flush();
                cancelled.Move(ServiceRunPhase.Stopping);
                Touched();
                reply = Reply(null, cancelled);
            }
            RecordRequestedStop(cancelled);
            SaveStatus(cancelled);
            return reply;
        }
        switch (request.Command)
        {
            case "activity":
                lock (_gate) return ServiceActivity.Encode(Activity());
            case "start" or "start-cli":
            {
                if (!_registration.Activated && SystemService.Read(_binding.ServiceName, _binding.OwnerSid)?.Activated != true)
                    return Reply("setup-incomplete");
                lock (_gate) if (Busy(request.BackupId!)) return Reply("busy");
                // The settings are read, and the run's records written,
                // outside the lock (review, 2 December 2026).
                var approved = SystemServiceRuns.Authorize(_installation, request.BackupId!, request.Operation!, ownerCommand: request.Command == "start-cli");
                WorkerRun run;
                lock (_gate)
                {
                    if (Busy(request.BackupId!)) return Reply("busy");
                    run = Reserve(request, approved);
                }
                Launch(run, request, approved, onlyTargets: request.OnlyTargets?.Split('|', StringSplitOptions.RemoveEmptyEntries));
                lock (_gate) return Reply(null, run);
            }
            case "measure":
                return _measurements.Start(request.Path!, new SourceSizeRules(request.Filters, request.SkipCloudOnly));
            case "measure-result":
                return _measurements.Result(request.RunId!);
            case "unlock":
                return Unlock(request);
        }
        lock (_gate) return Reply(null);
    }

    /// <summary>The run started last, with every run the service knows.</summary>
    /// <summary>The activity changed (a run started, moved, stopped or
    /// ended): a desktop waiting for that hears it at once (U224, owner: "the
    /// app is not supposed to use any CPU when not in use").</summary>
    /// <param name="progress">Only a run's progress moved: a hidden window
    /// waiting for runs to start or end is not woken (U224).</param>
    private void Touched(bool progress = false)
    {
        Interlocked.Increment(ref _activitySequence);
        if (!progress) Interlocked.Increment(ref _stateSequence);
        Interlocked.Exchange(ref _activityChanged, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }

    private long _activitySequence;
    private long _stateSequence;
    private TaskCompletionSource _activityChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Answers "activity-wait" once the activity differs from the one
    /// the desktop holds ("state-wait": once a run started, stopped or ended).
    /// Nothing answers on a timer (U224, owner: "purely event based"); a
    /// desktop that goes away ends the wait, so it never holds a connection.</summary>
    private async Task<byte[]> WaitForActivityAsync(long known, bool stateOnly, System.IO.Pipes.NamedPipeServerStream client, CancellationToken stop)
    {
        await WaitUntilChangedAsync(() => stateOnly ? Interlocked.Read(ref _stateSequence) : Interlocked.Read(ref _activitySequence),
            known, () => Volatile.Read(ref _activityChanged).Task, client, stop).ConfigureAwait(false);
        lock (_gate) return ServiceActivity.Encode(Activity());
    }

    /// <summary>Returns once <paramref name="seen"/> differs from <paramref name="known"/>;
    /// throws when the client disconnects first. The client sends nothing
    /// more until its answer, so a read that ends means it went away; that
    /// read is cancelled before the answer, and the pipe stays usable.</summary>
    internal static async Task WaitUntilChangedAsync(Func<long> seen, long known, Func<Task> changed, Stream client, CancellationToken stop)
    {
        using var listening = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var gone = client.ReadAsync(new byte[1], listening.Token).AsTask();
        var stopped = Task.Delay(Timeout.Infinite, listening.Token);
        try
        {
            while (seen() == known)
            {
                var next = changed();
                if (seen() != known) break;
                if (await Task.WhenAny(next, gone, stopped).ConfigureAwait(false) == gone)
                    throw new IOException("The desktop stopped waiting.");
                stop.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            listening.Cancel();
            try { await gone.ConfigureAwait(false); } catch (OperationCanceledException) { } catch (IOException) { }
        }
    }

    private static (long Known, bool StateOnly)? ActivityWait(byte[] request)
    {
        try
        {
            var parsed = ServiceHostRequest.Parse(request);
            return parsed.Command is "activity-wait" or "state-wait" && long.TryParse(parsed.Revision, System.Globalization.NumberStyles.AllowLeadingSign,
                System.Globalization.CultureInfo.InvariantCulture, out var known) ? (known, parsed.Command == "state-wait") : null;
        }
        catch (Exception) { return null; }
    }

    private ServiceActivity.Snapshot Activity()
    {
        var runs = _runs.Values.OrderBy(r => r.StartedUtc).Select(r => Snapshot(r, withTail: r.Active || ServiceActivity.JustEnded(r.Progress?.Result))).ToArray();
        var top = _latest is null ? new ServiceActivity.Snapshot(1, null, ServiceRunPhases.Name(ServiceRunPhase.Idle), null, null, null, null) : Snapshot(_latest, withTail: true);
        return top with { Runs = runs, Sequence = Interlocked.Read(ref _activitySequence), StateSequence = Interlocked.Read(ref _stateSequence) };
    }

    private static ServiceActivity.Snapshot Snapshot(WorkerRun run, bool withTail) => new(1, run.RunId, run.State, run.BackupId,
        run.Operation, run.StartedUtc, withTail || run.Progress is null ? run.Progress : run.Progress with { TranscriptTail = "" });

    private void Remember(WorkerRun run)
    {
        // A backup's earlier finished run makes way for this one.
        foreach (var old in _runs.Values.Where(r => !r.HoldsSlot && r.BackupId == run.BackupId && r.RunId != run.RunId).ToList())
            _runs.Remove(old.RunId);
        _runs[run.RunId] = run;
        Touched();
        if (_latest is null || run.StartedUtc >= _latest.StartedUtc) _latest = run;
    }

    private void RecordRequestedStop(WorkerRun run)
    {
        try { lock (_files) _recovery.StopRequested(run.RunId); }
        catch (Exception ex) { AppLogger.For<SystemBackupService>().Warning(ex, "Stop will proceed although its saved reason could not be updated"); }
    }

    /// <summary>A run the service's schedule started, not the owner (U173).</summary>
    internal static bool IsAutomatic(ServiceHostRequest request) => request.Command == "scheduled";

    /// <param name="checkId">The one check entry its schedule runs (U179);
    /// null runs every check of the backup (the owner's command line).</param>
    /// <summary>Takes a worker slot for the run, under <see cref="_gate"/>;
    /// <see cref="Launch"/> then starts it outside.</summary>
    private WorkerRun Reserve(ServiceHostRequest request, ServiceRunAuthorization.AuthorizedRun approved)
    {
        var run = new WorkerRun(Guid.NewGuid().ToString("N"))
        {
            Starting = true, BackupId = request.BackupId, Operation = request.Operation, Approved = approved, StartedUtc = DateTime.UtcNow,
        };
        run.Move(ServiceRunPhase.Starting);
        Remember(run);
        return run;
    }

    /// <summary>Writes the run's records and starts its worker, without
    /// holding <see cref="_gate"/>: the window's requests are answered meanwhile.</summary>
    private void Launch(WorkerRun run, ServiceHostRequest request, ServiceRunAuthorization.AuthorizedRun approved, string? checkId = null,
        IReadOnlyList<string>? onlyTargets = null)
    {
        var start = new ProcessStartInfo(Path.Combine(_installation, "Backspace.exe")) { UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = _binding.DataDirectory, RedirectStandardInput = true, RedirectStandardOutput = true };
        // stdout is the private framed worker feed, never a console log sink.
        start.Environment["BACKSPACE_DEBUG"] = "0";
        // Only the service's own schedule starts a run automatically; Run
        // now and the command line are the owner's (U173).
        start.Environment[ServiceApprovedWorker.AutomaticRunVariable] = IsAutomatic(request) ? "1" : "0";
        start.Environment[ServiceApprovedWorker.CheckIdVariable] = checkId ?? "";
        // Only the network destinations that waited (U226).
        start.Environment[ScheduledRuns.OnlyTargetsVariable] = onlyTargets is null ? "" : string.Join("|", onlyTargets);
        // "Run now anyway" (U226): the owner's run, not stopped by its conditions.
        start.Environment[ServiceApprovedWorker.WaiveConditionsVariable] = request.Command == "start-cli"
            ? new WaivedConditions(request.WaiveBattery, request.WaiveConditions).Encode() : "";
        // The run's identity is the worker's revision: its reason file is named after it.
        foreach (var argument in new[] { request.Command == "start-cli" ? "--service-worker-cli" : "--service-worker-owned",
            run.RunId, request.BackupId!, request.Operation! })
            start.ArgumentList.Add(argument);
        var process = new Process { StartInfo = start };
        var started = false;
        try
        {
            lock (_files)
                _recovery.Begin(new(1, run.RunId, approved.Backup.Id, approved.Backup.Name, approved.Kind,
                    run.StartedUtc!.Value, IsAutomatic(request), approved.Configuration.Notifications.OnFailure.Toast,
                    approved.Configuration.Notifications.OnFailure.Sound));
            SaveStatus(run);
            if (!process.Start()) throw new IOException("The backup worker could not start.");
            started = true;
            // The child waits for 'start' before touching a repository.
            if (!KillOnExitJobObject.TryAssign(process)) throw new IOException("The worker lifetime could not be protected.");
            lock (_gate)
            {
                // The service began stopping meanwhile: it no longer waits for this worker.
                if (_stop.IsCancellationRequested) throw new IOException("The background service is stopping.");
                run.Move(ServiceRunPhase.Running);
                run.Worker = process;
                run.Starting = false;
                run.Exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Touched();
            }
            SaveStatus(run);
            process.StandardInput.WriteLine("start"); process.StandardInput.Flush();
            _ = ObserveWorkerAsync(run, process, ReadProgressAsync(run, process, request.BackupId!));
        }
        catch
        {
            var stopped = !started;
            if (started)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); stopped = process.WaitForExit(2000); }
                catch { /* An uncertain child keeps the slot. */ }
            }
            lock (_gate)
            {
                run.Starting = false;
                if (stopped)
                {
                    run.Worker = null; run.Move(ServiceRunPhase.FailedToStart);
                    run.Exited?.TrySetResult(); run.Exited = null;
                }
                else
                {
                    run.Worker = process; run.Move(ServiceRunPhase.Unknown);
                    run.Exited ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                Touched();
            }
            if (stopped) process.Dispose();
            else _ = ObserveWorkerAsync(run, process, ReadProgressAsync(run, process, request.BackupId!));
            try { SaveStatus(run); } catch { /* Preserve the startup failure. */ }
            if (stopped) try { lock (_files) _ = _recovery.Recover(run.RunId); } catch (Exception ex) { AppLogger.For<SystemBackupService>().Error(ex, "The failed startup remains pending in its recovery record"); }
            throw;
        }
    }

    // Read until the worker's output ends, also while the service stops: a
    // stopping worker still writes its last progress and the run's record,
    // and with nobody reading, its pipe filled and it hung until the service
    // killed it 15 s later. Quit looked as if it had not worked, and the
    // run's final report was lost (U126, 4 November 2026).
    private Task ReadProgressAsync(WorkerRun run, Process process, string backupId) =>
        ReadWorkerAsync(process.StandardOutput.BaseStream, backupId, progress =>
        {
            lock (_gate)
            {
                if (!ReferenceEquals(process, run.Worker)) return null;
                run.Progress = progress;
                // Its progress, unless its state changed with it (a result).
                Touched(progress: progress.Result is null);
                return progress.LogRunId is { } id && run.SavedHistoryId != id ? id : null;
            }
        }, id =>
        {
            try { lock (_files) _recovery.TrackHistory(run.RunId, id); run.SavedHistoryId = id; }
            catch (Exception ex) { AppLogger.For<SystemBackupService>().Warning(ex, "The live run identity could not yet be retained"); }
        }, _stop.Token);

    /// <param name="seen">Takes each report; the run identity to keep, if any.</param>
    /// <param name="keep">Keeps it, on its own: a record Dropbox held for a few
    /// seconds kept the worker's output from being read, and its progress
    /// stopped for the rest of the run (review, 30 December 2026, U463).</param>
    internal static async Task ReadWorkerAsync(Stream output, string backupId, Func<ServiceActivity.Progress, string?> seen, Action<string> keep, CancellationToken stopping)
    {
        var keeping = Task.CompletedTask;
        try
        {
            while (true)
            {
                var bytes = await BackupServicePipe.ReadMessageAsync(output, TimeSpan.FromMinutes(1), CancellationToken.None).ConfigureAwait(false);
                if (seen(ServiceActivity.ParseProgress(bytes, backupId)) is { } id && keeping.IsCompleted) keeping = Task.Run(() => keep(id));
            }
        }
        catch (EndOfStreamException) { }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppLogger.For<SystemBackupService>().Warning(ex, "Live worker activity could not be read");
            // Keep emptying its output until it ends: with nobody reading, the
            // worker's next write blocked once the pipe was full, and it never
            // exited, so its backup stayed "running" and was refused on every
            // schedule (review, 30 November 2026). A worker waiting a minute
            // for a file Dropbox holds, before its first frame, got here.
            try { await output.CopyToAsync(Stream.Null).ConfigureAwait(false); }
            catch (Exception drain) when (drain is IOException or ObjectDisposedException or InvalidOperationException) { }
        }
        await keeping.ConfigureAwait(false);
    }

    private async Task ObserveWorkerAsync(WorkerRun run, Process process, Task progress)
    {
        await process.WaitForExitAsync().ConfigureAwait(false);
        try { await progress.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
        catch (System.TimeoutException) { }
        var exitCode = process.ExitCode;
        var state = ServiceRunPhases.EndOf(exitCode);
        ServiceActivity.Progress? live, outcome = null;
        lock (_gate) live = run.Progress;
        // The records are written outside the lock: Dropbox holding one for
        // a minute no longer delays the window's requests (review, 2 December 2026).
        lock (_files)
        {
            try
            {
                if (live?.Result is { } known) { _recovery.TrackHistory(run.RunId, known.Id); _recovery.Confirm(run.RunId); }
                // A check or cleanup reports no live result, but saves its own
                // history: that is its result, not an interruption, whatever
                // the exit code (lab VM, 2 November 2026: a successful check
                // showed "stopped unexpectedly"; owner, November 2026: every
                // skipped or failed check and cleanup did too, U263).
                else if (SavedOutcome(run) is { } saved)
                {
                    // Which run it was, also for the schedule: a cleanup that had
                    // waited and now ran was never noted as done, and ran again
                    // after each network change (U463).
                    run.SavedHistoryId = saved.Id;
                    _recovery.TrackHistory(run.RunId, saved.Id); _recovery.Confirm(run.RunId);
                    // Without its log paths (U256): the window refuses a report
                    // carrying them, and showed "Cannot reach the background
                    // backup service" from the first finished check or cleanup on.
                    outcome = new(saved.BackupId, 0, "", [], [], ServiceActivity.Metadata(saved), LogRunId: saved.Id);
                }
                // A clean exit with nothing saved: it had nothing to do (a
                // check or cleanup of a backup with nothing stored yet, U257).
                else if (exitCode == 0) _recovery.Confirm(run.RunId);
                else if (_recovery.Recover(run.RunId, FailureReason(run)) is { } recovered && run.BackupId is not null)
                    outcome = new(run.BackupId, 0, "", [], [], ServiceActivity.Metadata(recovered), LogRunId: recovered.Id);
            }
            catch (Exception ex) { AppLogger.For<SystemBackupService>().Error(ex, "The interrupted worker outcome remains pending for recovery"); }
            // Its receipt is saved before the run stops being active, so a
            // status request always finds one or the other.
            try { new ServiceRunJournal(_binding.DataDirectory).Save(ReplyOf(run.RunId, ServiceRunPhases.Name(state), exitCode, null)); }
            catch (Exception ex) { AppLogger.For<SystemBackupService>().Error(ex, "Could not save service worker exit"); }
        }
        lock (_gate)
        {
            run.Result = exitCode; run.Move(state);
            if (outcome is not null) run.Progress = outcome;
            run.Worker = null;
            Touched();
            run.Exited?.TrySetResult(); run.Exited = null;
        }
        process.Dispose();
        // A run you started ended: a check may follow its backup now (U266).
        _schedule?.Wake();
        SendWaitingPings();
    }

    private int _sendingPings;

    /// <summary>Its workers keep theirs in the service's own folder, the
    /// window in the settings folder.</summary>
    internal static string[] PingFolders(string installation, string data) => [data, ServicePortableLayout.Config(installation)];

    /// <summary>A Healthchecks.io ping its run could not send before its
    /// program ended (no network): sent from here, once a minute while one
    /// waits (U463). Nothing runs when none does.</summary>
    private void SendWaitingPings()
    {
        if (Interlocked.Exchange(ref _sendingPings, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                while (await HealthcheckService.SendWaitingOfAsync(PingFolders(_installation, _binding.DataDirectory)).ConfigureAwait(false)) await Task.Delay(HealthcheckService.LateRetryEvery, _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { AppLogger.For<SystemBackupService>().Warning(ex, "The Healthchecks.io pings waiting for the network could not be tried"); }
            finally { Interlocked.Exchange(ref _sendingPings, 0); }
        });
    }

    /// <summary>A backup's runs, the service's and the window's (U266, U268).</summary>
    private IReadOnlyList<RunRecord> RunHistory(Backup backup)
        => new LogStore(Path.Combine(_binding.DataDirectory, "logs", "engine")).LoadHistoryByBackupId(backup.Id)
            .Concat(new LogStore(Path.Combine(ServicePortableLayout.Config(_installation), "logs", "engine")).LoadHistoryByBackupId(backup.Id))
            .GroupBy(r => r.Id).Select(g => g.First()).OrderByDescending(r => r.StartedUtc).ToList();

    private RunRecord? SavedOutcome(WorkerRun run)
    {
        if (run.BackupId is null || run.StartedUtc is not { } started || run.Approved is not { } approved) return null;
        try
        {
            return CheckRunWording.OutcomeOf(approved.Kind, new LogStore(Path.Combine(_binding.DataDirectory, "logs", "engine")).LoadTimelineByBackupId(run.BackupId), started);
        }
        catch (Exception ex) { AppLogger.For<SystemBackupService>().Warning(ex, "Could not read the finished run's history"); return null; }
    }

    private string? FailureReason(WorkerRun run)
    {
        try
        {
            var path = Path.Combine(_binding.DataDirectory, ServiceNetworkShares.ReasonFileFor(run.RunId));
            if (File.Exists(path) && new FileInfo(path).Length is > 0 and < 2048)
            {
                var reason = File.ReadAllText(path).Trim();
                File.Delete(path);
                if (reason.Length > 0) return reason;
            }
            else if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        try { return run.Approved is { } approved ? ServiceApprovedWorker.MissingDestination(approved) : null; }
        catch (Exception) { return null; }
    }

    /// <summary>The owner's backups as saved, re-read every minute; null while
    /// setup or removal is unfinished or the settings cannot be read.</summary>
    private IReadOnlyList<SchedulePlan>? SchedulePlans()
    {
        if (!_registration.Activated && SystemService.Read(_binding.ServiceName, _binding.OwnerSid)?.Activated != true) return null;
        AppConfig config;
        try { config = ServiceConfigurationComparison.ReadDesktop(_installation); _unreadableSettingsLogged = false; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            if (!_unreadableSettingsLogged) AppLogger.For<SystemBackupService>().Warning(ex, "Scheduled backups wait until the saved settings can be read");
            _unreadableSettingsLogged = true;
            return null;
        }
        _scheduleDestinations = config.Destinations;
        _longestRun = (config.Limits ?? new BackupLimits()).LongestRun;
        // The owner's "Keep logs for" and detail level, for the service's own
        // log and the run records it writes (U390); it started with the defaults.
        AppLogger.Initialize(config.Logging ?? new LoggingSettings());
        return SchedulePlan.From(config).Where(p => SystemServiceRuns.RunsOnItsOwn(p.Backup, config)).ToList();
    }

    private async Task<bool> RunScheduledAsync(SchedulePlan plan, CancellationToken ct)
    {
        // Waiting destinations removed from the backup meanwhile: nothing to run (U226).
        if (plan.OnlyTargets is { } only && !plan.Backup.Targets.Any(t => only.Contains(Backup.TargetKey(t.DestinationId, t.StorageName))))
        {
            ScheduleLoop.ReportWaiting([], needsChange: false);
            // Their waiting cleanup goes with them (U414).
            if (plan.CleanupCatchUp) ScheduleLoop.ReportCleanup([], only);
            return true;
        }
        Task exited;
        WorkerRun run;
        bool NotStarted()
        {
            ScheduleLoop.ReportNotStarted("another run of this backup is still going; it starts when that one ends");
            return false;
        }
        lock (_gate) if (Busy(plan.Backup.Id)) return NotStarted();
        var operation = plan.Kind.ToString().ToLowerInvariant();
        // Settings read and records written outside the lock (review, 2 December 2026).
        var approved = SystemServiceRuns.Authorize(_installation, plan.Backup.Id, operation, ownerCommand: false);
        var request = new ServiceHostRequest(1, "scheduled", null, plan.Backup.Id, operation);
        lock (_gate)
        {
            if (Busy(plan.Backup.Id)) return NotStarted();
            run = Reserve(request, approved);
        }
        Launch(run, request, approved, plan.Check?.Id, plan.OnlyTargets);
        lock (_gate) exited = run.Exited?.Task ?? Task.CompletedTask;
        // A time limit or battery stops the worker, then waits for it. When
        // the service itself stops, OnStop tells the worker why (U131).
        using (ct.Register(() =>
        {
            if (_stop.IsCancellationRequested) return;
            lock (_gate) try { run.Worker?.StandardInput.WriteLine("cancel"); run.Worker?.StandardInput.Flush(); } catch (Exception) { }
        }))
            await exited.ConfigureAwait(false);
        // The worker succeeded: not run again for a condition that began
        // after it (U185).
        lock (_gate) if (run.Result == 0) ScheduleLoop.ReportCompleted();
        // Network destinations it left waiting run once the network allows
        // (U226), and cleanups that wait for theirs once they can be reached
        // (U414). A waiting cleanup that still waits saves no record: it
        // stays waiting.
        if ((plan.Kind == ScheduledTaskKind.Backup || plan.CleanupCatchUp) && run.SavedHistoryId is { } historyId)
        {
            try
            {
                ScheduledRuns.ReportWaiting(new LogStore(Path.Combine(_binding.DataDirectory, "logs", "engine"))
                    .LoadHistoryByBackupId(plan.Backup.Id).FirstOrDefault(r => r.Id == historyId));
            }
            catch (Exception ex) { AppLogger.For<SystemBackupService>().Warning(ex, "Could not read which destinations wait for the network"); }
        }
        return true;
    }

    private byte[] Reply(string? error, WorkerRun? run = null)
    {
        run ??= _latest;
        return ReplyOf(run?.RunId, run?.State ?? ServiceRunPhases.Name(ServiceRunPhase.Idle), run?.Result, error);
    }

    private static byte[] ReplyOf(string? runId, string state, int? exitCode, string? error)
        => JsonSerializer.SerializeToUtf8Bytes(new { version = 1, runId, state, exitCode, error });

    /// <summary>Never called holding <see cref="_gate"/>: the run's state is
    /// read under it, the file written outside.</summary>
    private void SaveStatus(WorkerRun run)
    {
        byte[] status;
        lock (_gate) status = Reply(null, run);
        lock (_files) new ServiceRunJournal(_binding.DataDirectory).Save(status);
    }

    protected override void OnStop() => Stop(shuttingDown: false);

    /// <summary>Windows shutting down or restarting. Windows takes no request
    /// for more time then: asking threw "UpdatePendingStatus can only be called
    /// during the handling of Start, Stop, Pause and Continue commands", and the
    /// service ended on that error with a backup running (another computer,
    /// 1.6.5, 11 December 2026). The backup is still resumed at the next start.</summary>
    protected override void OnShutdown() => Stop(shuttingDown: true);

    private void Stop(bool shuttingDown)
    {
        // Not Cancel(): it runs what waits on it here, and a stop that waits for
        // any of that has no limit.
        var told = _stop.CancelAsync();
        // Stopped by Quit: no start triggers while it holds (U261).
        try
        {
            if (SystemServiceLifetime.StaysQuit(_binding.DataDirectory, out _))
                SystemServiceTriggers.SetForOwnService(_binding.ServiceName, on: false);
        }
        catch (Exception ex) { AppLogger.For<SystemBackupService>().Warning(ex, "Could not pause the service's start triggers"); }
        List<Process> children;
        lock (_gate)
        {
            children = [];
            foreach (var run in _runs.Values.Where(r => r.Active))
            {
                RecordRequestedStop(run);
                // Windows shutting down or restarting, an update or Quit: a
                // backup is resumed when the service runs again, and its
                // history says "Interrupted", not "Stopped" (U131).
                var resumes = run.Approved is { } approved && ResumeLater(run.BackupId, approved.Kind, stopped: true);
                try { run.Worker!.StandardInput.WriteLine(resumes ? "interrupt" : "cancel"); run.Worker.StandardInput.Flush(); } catch (IOException) { }
                children.Add(run.Worker!);
            }
        }
        if (children.Count > 0)
        {
            if (!shuttingDown) RequestAdditionalTime(20000);
            var deadline = DateTime.UtcNow.AddSeconds(15);
            foreach (var child in children)
            {
                try
                {
                    var left = deadline - DateTime.UtcNow;
                    if (!child.WaitForExit(left > TimeSpan.Zero ? left : TimeSpan.Zero)) child.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { }
            }
        }
        // Never without end: on 23 December 2026 a service told to stop 0.1
        // seconds after it started never did, which would have failed a Quit,
        // an update or turning administrator access off. Nothing is lost by
        // going: its workers have ended, and what they left is read at the next start.
        var loops = Task.WhenAll(told, _lifetime ?? Task.CompletedTask, _keeping ?? Task.CompletedTask);
        if (!loops.IsCompleted)
        {
            if (!shuttingDown) RequestAdditionalTime((int)LoopsEndWithin.TotalMilliseconds + 5000);
            if (!((IAsyncResult)loops).AsyncWaitHandle.WaitOne(LoopsEndWithin))
                AppLogger.For<SystemBackupService>().Warning("The background service's own work did not end within {Limit} s, so it stops without it (it was {Step})", LoopsEndWithin.TotalSeconds, _step);
        }
        AppLogger.For<SystemBackupService>().Information("The background service stopped");
        // Closed normally: the next start must not report it as a crash
        // (U391; the owner's log said so after each Quit).
        AppLogger.Shutdown();
    }

}
