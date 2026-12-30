using System;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Backspace.Services.Platform.Windows;

/// <summary>Run now, Save and run, and the owner's command line, sent to the
/// background service. The client starts the approved run and follows it to
/// its result, asking its state only when the service says its activity
/// changed. The run belongs to the service: it goes on if the window or
/// command line crashes, and only a stop the user asks for ends it.</summary>
internal static class ServiceScheduledRun
{
    internal sealed record Response(int Version, string? RunId, string State, int? ExitCode, string? Error);
    private static readonly TimeSpan ExchangeTimeout = TimeSpan.FromSeconds(8);
    internal static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(20);

    internal static async Task<int> RunApprovedAsync(string installation, ServiceWorkerBinding binding,
        string revision, string backupId, string operation, CancellationToken cancellation, Action<string>? status = null,
        Action<string>? queued = null, bool commandLine = false, WaivedConditions waived = default,
        System.Collections.Generic.IReadOnlyList<string>? onlyTargets = null)
    {
        // The service runs the settings as saved (U100); the revision is unused.
        revision = Guid.NewGuid().ToString("N");
        var run = SystemServiceRuns.Authorize(installation, backupId, operation, ownerCommand: true);
        var request = new ServiceHostRequest(1, "start-cli", revision, backupId, operation, WaiveConditions: waived.Metered,
            WaiveBattery: waived.Battery, OnlyTargets: onlyTargets is { Count: > 0 } ? string.Join("|", onlyTargets) : null);
        ServiceHostRequest.Parse(JsonSerializer.SerializeToUtf8Bytes(request, ServiceRunAuthorization.Json));
        var schedule = operation switch
        {
            "check" => null, // Checks are not paused on their own (U179).
            "prune" => run.Backup.PruneSchedule,
            _ => run.Backup.Schedule,
        };
        if (schedule?.PausedUntilUtc > DateTime.UtcNow)
        { status?.Invoke($"Paused until {schedule.PausedUntilUtc:O}. Nothing was started."); return 0; }
        using var controller = new ServiceController(binding.ServiceName);
        // The owner's command line runs even after Quit, without bringing the
        // schedule back (U180); Run now comes from an open Backspace.
        ServiceRegistration.EnsureRunning(controller, StartTimeout, commandLine ? [SystemServiceLifetime.ForCommand] : []);
        // The command line prints what the run does (U180).
        var transcript = commandLine && status is not null ? new CommandLineTranscript(backupId, DateTime.UtcNow, status) : null;
        Backspace.Models.RunRecord? result = null;
        async Task ShowProgressAsync(bool finished, CancellationToken token)
        {
            if (transcript is null) return;
            try
            {
                var activity = await ServiceActivity.ReadAsync(binding, token).ConfigureAwait(false);
                transcript.Show(activity);
                if (finished) { transcript.ShowSummary(activity); result = transcript.Result(activity); }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            { AppLogger.For(nameof(ServiceScheduledRun)).Debug(ex, "The command line could not read the run's progress"); }
        }
        Response? ended = null;
        // A monitor with nothing to wait for (no service before) asks now (U224).
        BackgroundServiceActivity.Poke();
        // Event based (U224): the first look reads the activity, each later one
        // waits until it differs from the last seen, so a change between two
        // looks is never missed. The command line prints progress, so it wakes
        // on every change; the window, only when a run starts, stops or ends.
        ServiceActivity.Snapshot? seen = null;
        async Task NextChangeAsync(CancellationToken token)
        {
            seen = seen is null ? await ServiceActivity.ReadAsync(binding, token).ConfigureAwait(false)
                : await ServiceActivity.WaitAsync(binding, transcript is null ? seen.StateSequence : seen.Sequence,
                    stateOnly: transcript is null, token).ConfigureAwait(false);
            transcript?.Show(seen);
        }
        var code = await RunAsync(request, async (message, token) =>
        {
            using var pipe = await BackupServicePipe.ConnectAsync(binding.ServiceName + "-runs",
                binding.ServiceSid, ExchangeTimeout, token).ConfigureAwait(false);
            await BackupServicePipe.WriteMessageAsync(pipe,
                JsonSerializer.SerializeToUtf8Bytes(message, ServiceRunAuthorization.Json), ExchangeTimeout, token).ConfigureAwait(false);
            var bytes = await BackupServicePipe.ReadResponseAsync(pipe, ExchangeTimeout, token).ConfigureAwait(false);
            return JsonSerializer.Deserialize<Response>(bytes, ServiceRunAuthorization.Tolerant)
                ?? throw new InvalidDataException("The backup service returned an empty status.");
        }, delay: NextChangeAsync,
            cancellation, outcome => ended = outcome, queued).ConfigureAwait(false);
        // What it did, then how it ended. The worker's exit code says only
        // whether the run was a plain success; a script is told what its record
        // says, as when the run is not the service's (U463).
        await ShowProgressAsync(true, CancellationToken.None).ConfigureAwait(false);
        if (ended?.State != "paused" && result is not null) code = Backspace.Models.ServiceRunPhases.CommandLineCode(result);
        if (ended is not null)
            status?.Invoke(ended.State == "paused" ? "Automatic backups are paused for this Windows session. Nothing was started."
                : code == 0 ? $"Command finished. See Activity & logs for the {ServiceCommandLineRun.Noun(operation)} result."
                : "The operation did not finish successfully. See Activity & logs for details.");
        return code;
    }

    /// <summary>Shown while the service can't start the run yet.</summary>
    internal const string BusyReason = "waiting for the background service to start it";

    /// <summary>How many lost status replies in a row are asked again before
    /// the run's result counts as unknown.</summary>
    internal const int StatusRetries = 3;

    /// <summary>Shortened by tests.</summary>
    internal static TimeSpan AskAgainAfter = TimeSpan.FromSeconds(1);

    internal static async Task<int> RunAsync(ServiceHostRequest start,
        Func<ServiceHostRequest, CancellationToken, Task<Response>> exchange,
        Func<CancellationToken, Task> delay, CancellationToken cancellation, Action<Response>? finishedResponse = null,
        Action<string>? queued = null, bool commandLine = false)
    {
        // Waiting for the service to say that something changed only spares
        // asking for nothing: when it can't be waited for, the state is asked
        // again after a moment. Taken for a stop, it stopped a backup that was
        // going well (review, 30 December 2026, U463).
        async Task ChangeAsync()
        {
            try { await delay(cancellation).ConfigureAwait(false); }
            catch (Exception ex) when (!cancellation.IsCancellationRequested)
            {
                AppLogger.For(nameof(ServiceScheduledRun)).Debug(ex, "The service's activity could not be waited for; its state is asked instead");
                await Task.Delay(AskAgainAfter, cancellation).ConfigureAwait(false);
            }
        }
        string? runId = null;
        var finished = false;
        try
        {
            Response response;
            try { response = await exchange(start, cancellation).ConfigureAwait(false); }
            // Only its answer's time ran out: nobody stopped anything.
            catch (OperationCanceledException ex) when (!cancellation.IsCancellationRequested)
            { throw new IOException("The background service did not answer.", ex); }
            // Only an explicit refusal is safe to retry. A missing start reply
            // is uncertain and must never launch a duplicate operation.
            // Busy: this backup already runs in the service, or the service
            // has as many workers as it starts at once. The card says so
            // instead of "Running" (U156).
            var waited = false;
            while (response.Version == 1 && response.Error == "busy")
            {
                if (!waited) { waited = true; queued?.Invoke(BusyReason); }
                await ChangeAsync().ConfigureAwait(false);
                try { response = await exchange(start, cancellation).ConfigureAwait(false); }
                catch (OperationCanceledException ex) when (!cancellation.IsCancellationRequested)
                { throw new IOException("The background service did not answer.", ex); }
            }
            if (waited) queued?.Invoke("");
            // A paused schedule did not start a worker. No guessed identity,
            // status request or cancellation is sent for the preceding run.
            if (response is { Version: 1, State: "paused", RunId: null, ExitCode: 0, Error: null })
            { finishedResponse?.Invoke(response); return 0; }
            if (response.Version != 1 || response.Error is not null
                || !Guid.TryParseExact(response.RunId, "N", out _))
                throw new IOException("The backup service did not accept the scheduled run.");
            runId = response.RunId;
            while (true)
            {
                if (response.Version != 1 || response.RunId != runId)
                    throw new IOException("The scheduled backup's result could not be confirmed.");
                var phase = Backspace.Models.ServiceRunPhases.Parse(response.State);
                if (phase is Backspace.Models.ServiceRunPhase.Completed or Backspace.Models.ServiceRunPhase.Failed)
                {
                    if (response.ExitCode is null || Backspace.Models.ServiceRunPhases.EndOf(response.ExitCode.Value) != phase
                        || response.Error is not (null or "not-running"))
                        throw new IOException("The backup service returned an inconsistent result.");
                    finished = true;
                    finishedResponse?.Invoke(response);
                    return response.ExitCode.Value;
                }
                if (response.Error is not null || phase is not (Backspace.Models.ServiceRunPhase.Running or Backspace.Models.ServiceRunPhase.Stopping))
                    throw new IOException("The scheduled backup could not continue.");
                await ChangeAsync().ConfigureAwait(false);
                // A status reply lost once (the service busy for a moment, its
                // connections all taken) is asked again: giving up at once
                // stopped a run that was going well, recorded as stopped by
                // you (review, 30 November 2026). Repeated losses end the
                // following, never the run.
                for (var lost = 0; ; lost++)
                {
                    try
                    {
                        response = await exchange(new ServiceHostRequest(1, "run-status", RunId: runId), cancellation).ConfigureAwait(false);
                        break;
                    }
                    catch (Exception ex) when (lost < StatusRetries && !cancellation.IsCancellationRequested
                        && ex is IOException or System.TimeoutException or OperationCanceledException)
                    {
                        await ChangeAsync().ConfigureAwait(false);
                    }
                    catch (OperationCanceledException ex) when (!cancellation.IsCancellationRequested)
                    { throw new IOException("The background service did not answer.", ex); }
                }
            }
        }
        finally
        {
            // Only when asked to stop: the service records it as stopped by
            // you, and doesn't resume it. A run that can't be followed goes on.
            if (runId is not null && !finished && cancellation.IsCancellationRequested)
            {
                // Never cancel an unknown/newer run or retry a start whose
                // reply was lost. A run whose window or command line was killed goes on.
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await exchange(new ServiceHostRequest(1, "cancel", RunId: runId), timeout.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or SecurityException) { }
            }
        }
    }
}
