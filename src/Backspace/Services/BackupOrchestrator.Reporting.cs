using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.ViewModels;

namespace Backspace.Services;

// Post-run reporting half of BackupOrchestrator: toast, email,
// Healthchecks ping, history persistence, summary/body formatting.
// Triggered from FinaliseRunOwnershipAsync in the main file once the
// per-cell loop's RunRecord is sealed.
public sealed partial class BackupOrchestrator
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _healthcheckFailedRuns = new();

    private static string? HealthcheckAddress(Backup backup) =>
        !string.IsNullOrWhiteSpace(backup.HealthcheckPingUrl) ? backup.HealthcheckPingUrl : backup.HealthcheckId;

    private async Task SendHealthcheckTerminalAsync(Backup backup, RunRecord record)
    {
        var alreadyFailed = _healthcheckFailedRuns.TryRemove(record.Id, out _);
        var address = HealthcheckAddress(backup);
        if (address is null) return;
        var body = BuildEmailBody(backup, record);
        if ((record.Status is BackupRunStatus.Success or BackupRunStatus.Warning) && !HasIncompleteBackupCoverage(backup, record))
            await _hc.PingSuccessAsync(address, body, CancellationToken.None);
        else if (record.Status == BackupRunStatus.Failed && !alreadyFailed)
            await _hc.PingFailureAsync(address, body, CancellationToken.None);
    }

    internal async Task SendAlertsAsync(Backup backup, RunRecord record)
    {
        // Config writes publish a fresh snapshot. Resolve current grace/cap
        // timestamps, including edits made while this backup was running.
        // A run of only the destinations that waited stays one: against all of
        // them it looked incomplete, and its success was never sent to
        // Healthchecks.io (review, 28 December 2026, U463).
        backup = _config.Current.Backups.FirstOrDefault(b => b.Id == backup.Id) is { } saved
            ? ScheduledRuns.ForTargets(saved, backup.OnlyTargets) : backup;
        // Machine monitoring gets every run's terminal signal, independent
        // of human notification caps and slow email delivery. Sent beside
        // the rest: a ping waiting for the network (U399) never holds back
        // the notification.
        var ping = SendHealthcheckTerminalAsync(backup, record);
        try { await SendPersonAlertsAsync(backup, record).ConfigureAwait(false); }
        finally { await ping.ConfigureAwait(false); }
    }

    private async Task SendPersonAlertsAsync(Backup backup, RunRecord record)
    {
        var now = DateTime.UtcNow;
        // You stopped it yourself, or it resumes by itself: nothing to tell
        // you (U242, U322); only an outcome is (U413).
        if (!RunLifecycle.IsOutcome(RunLifecycle.StateOf(record))) return;
        if (record.Status == BackupRunStatus.Skipped && backup.IsWithinSkipGrace(now)) return;
        // Backed up, its network destinations waiting for the network (U226):
        // as quiet as a skipped run. The card says so, and Healthchecks.io
        // gets no success ping, so an outage longer than its period alerts.
        // The same for one its conditions cut short after a part it finished.
        if (record.Status == BackupRunStatus.Warning && OnlyWaits(record) && backup.IsWithinSkipGrace(now)) return;
        // Daily cap: at most one notification per backup per 24h
        // window FOR THE SAME STATUS. A status transition (Success →
        // Failed, Skipped → Failed, Failed → Success "we're back") is
        // always a fresh fire — the original "any severity within 24h"
        // shape silently suppressed a Failed at 17:00 after a Success
        // at 09:00, which code-review correctly flagged as a real
        // silent-failure footgun. Repeat fires of the same status get
        // capped: an hourly backup that keeps failing stops at one
        // toast/email per calendar day until the status changes; daily or rarer
        // backups are never capped (Backup.RunsSeveralTimesADay).
        if (backup.IsWithinNotificationDailyCap(now, record.Status))
        {
            _log.Information(
                "Notification suppressed for {Name} ({Status}): already notified of this result today (last fired {Last:o})",
                backup.Name, record.Status, backup.LastNotificationFiredUtc);
            return;
        }
        var severity = record.Status switch
        {
            BackupRunStatus.Success => NotificationSeverity.Success,
            BackupRunStatus.Warning => NotificationSeverity.Warning,
            BackupRunStatus.Failed  => NotificationSeverity.Failure,
            BackupRunStatus.Skipped => NotificationSeverity.Warning,
            _                       => NotificationSeverity.Info,
        };

        // Toast title: lead with the app name so the user sees who the
        // notification is from in the action-center list (Windows just
        // shows the title in the strip, not the app icon's owner). The
        // backup's own name + verdict goes in the title body.
        var verdict = record.Status switch
        {
            BackupRunStatus.Success => "completed",
            BackupRunStatus.Warning => "completed with warnings",
            BackupRunStatus.Failed  => "FAILED",
            BackupRunStatus.Skipped => "skipped",
            _                       => record.Status.ToString().ToLowerInvariant(),
        };
        var title = $"Backspace: «{backup.Name}» {verdict}";

        // Toast body: useful one-liner. For failures, surface the most
        // common reason instead of the generic summary, plus a hint
        // that the user can see logs in Activity & logs.
        string detail;
        if (record.Status == BackupRunStatus.Failed)
        {
            var firstError = record.Errors.Count > 0 ? record.Errors[0] : null;
            // restic's reason can come with a command and long local paths.
            // Read the full diagnostic before shortening the visible message.
            detail = firstError?.Contains("Fatal: wrong password or no key found", StringComparison.OrdinalIgnoreCase) == true
                ? "The backup could not unlock this destination. Check its backup password in Destinations."
                : firstError is null
                ? $"{record.Summary}. Open Backspace → Activity & logs for details."
                : $"{firstError}\nOpen Backspace → Activity & logs for the full run history.";
            // Cap toast detail length — Windows truncates aggressively.
            if (detail.Length > 350) detail = detail[..347] + "...";
        }
        else
        {
            detail = $"{record.Summary}";
        }

        // Click-to-logs: clicking the toast body navigates to the
        // Backups → Activity & logs tab and pre-selects this backup's
        // exact run, even when a newer run finished before the click.
        var onClick = OpenRunOnClick(backup.Id, record.Id);
        // Pick the per-event channel matrix the user configured for
        // this verdict. Warning runs ride the Failure row (they share
        // the "something needs your attention" semantics) — keeps the
        // matrix to three rows in Settings instead of four.
        var notifications = _config.Current.Notifications;
        var channels = record.Status switch
        {
            BackupRunStatus.Success => notifications.OnSuccess,
            BackupRunStatus.Warning => notifications.OnFailure,
            BackupRunStatus.Failed  => notifications.OnFailure,
            BackupRunStatus.Skipped => notifications.OnSkipped,
            _ => notifications.OnSuccess,
        };

        await TellAsync(backup, record, title, detail, severity, channels, onClick, "backup").ConfigureAwait(false);

        // Stamp the daily-cap clock NOW that we've actually fired the
        // notifications above. Stash BOTH the timestamp and the status
        // — the cap is per-(backup, status) so a status TRANSITION
        // always breaks through, but two failures within 24h of each
        // other get capped. Bump even when the matrix had every
        // channel off — the user's intent is "I've been told about
        // this status today," not "a transport-layer succeeded today."
        // Suppressed-by-cap branches earlier return without reaching
        // here, so the timestamp only moves on a real fire attempt.
        _config.UpdateQuiet(cfg =>
        {
            var b = cfg.Backups.FirstOrDefault(x => x.Id == backup.Id);
            if (b is null) return;
            b.LastNotificationFiredUtc = now;
            b.LastNotifiedStatus = record.Status;
        });
    }

    /// <summary>The notification, sound and email of one result, through the
    /// channels chosen for it in Settings.</summary>
    /// <param name="what">"backup", "check" or "cleanup", for the email
    /// problem notice: that result is unchanged.</param>
    private async Task TellAsync(Backup backup, RunRecord record, string title, string detail, NotificationSeverity severity,
        NotificationChannels channels, Action onClick, string what)
    {
        // Fire-and-forget the toast: NotifyAsync's "Failure" path
        // shows a topmost alert whose Task completes only when the
        // user dismisses it. Awaiting that pinned RunBackupAsync's
        // own Task open, which in turn pinned UI state ("Running…",
        // "Verifying…", "Queued — …") until the user closed the
        // alert. The user reported: "Notification is fire and
        // forget, it should not prevent the UI from being updated."
        // Errors land in the app log via the lambda's catch.
        async Task DeliverAsync()
        {
            try { await _notify.NotifyAsync(title, detail, severity, onClick, dismissAfter: null, channelsOverride: channels,
                backupId: backup.Id, runId: record.Id); }
            catch (Exception ex) when (_notify.DurableDelivery is null) { _log.Warning(ex, "NotifyAsync threw for {Name}", backup.Name); }
        }
        // A service worker can exit immediately after this method. Its durable
        // queue write must finish first; an interactive sticky alert must not
        // hold a backup open until someone dismisses the window.
        if (_notify.DurableDelivery is not null) await DeliverAsync();
        else _ = Task.Run(DeliverAsync);

        // Email gating moved into the same per-event matrix as toast +
        // sound (was previously a separate Mail.OnSuccess/Failure/Skip
        // triplet). The Mail provider config still lives in MailSettings
        // — that's the SMTP / API side, not the "when to send" side.
        if (channels.Email)
        {
            var sent = await _mail.SendAsync(title, BuildEmailBody(backup, record, _config.Current.Mail.IncludeDetails), CancellationToken.None);
            if (!sent.Succeeded && !sent.Disabled)
            {
                var delivery = _notify.NotifyAsync("Backspace: email alerts need attention",
                    sent.Detail + $"\nYour {what} result is unchanged. Open Settings → Email to fix delivery.",
                    NotificationSeverity.Warning, () => AppNavigator.Go(NavItem.Settings), null,
                    new NotificationChannels { Toast = true, Sound = false, Email = false });
                if (_notify.DurableDelivery is not null) await delivery;
            }
        }
    }

    /// <summary>How long a check or cleanup that keeps failing stays quiet
    /// after telling you (U422): one after each hourly backup tells about
    /// once a day; a daily one tells each time.</summary>
    internal static readonly TimeSpan MaintenanceRepeatQuiet = TimeSpan.FromHours(20);

    /// <summary>A check or cleanup result that needs you: it failed, or it
    /// warned about something. Not one that merely waited for a destination
    /// while it passed on the others.</summary>
    internal static bool MaintenanceNeedsYou(RunRecord run) => run.Status == BackupRunStatus.Failed
        || run.Status == BackupRunStatus.Warning && (run.Cells.Count == 0 || run.Cells.Any(c => c.Status is BackupRunStatus.Warning or BackupRunStatus.Failed));

    /// <summary>A check or cleanup that ended with a result: not one that
    /// waited, was stopped by you or Backspace, or had nothing to do.</summary>
    private static bool MaintenanceHasResult(RunRecord run) => run.EndedUtc is not null && !run.NotRecorded
        && RunLifecycle.StateOf(run) is RunState.Succeeded or RunState.Warned or RunState.Failed;

    /// <summary>The same check entry, or both cleanups.</summary>
    private static bool SameMaintenance(RunRecord a, RunRecord b) => a.Kind == b.Kind
        && (a.Kind != RunKind.Check || string.Equals(a.CheckId, b.CheckId, StringComparison.Ordinal));

    /// <summary>Whether this check or cleanup tells you (U422, owner 19
    /// December 2026: "Does backspace send notifications about failed checks
    /// or cleanups like for backups? Seems it should."), from the earlier
    /// results of the same check: one that needs you tells, then again only
    /// after <see cref="MaintenanceRepeatQuiet"/> while it keeps failing; the
    /// first that passes after a failure it told says so. A destination that
    /// failed passes again only by a check there: one of the cloud alone said
    /// "passes again" while the disk was still damaged (review, 30 December
    /// 2026, U463).</summary>
    /// <param name="places">The backup's destinations now, by <see cref="MaintenancePlace"/>: one taken out is not waited for.</param>
    internal static bool ShouldTellMaintenance(RunRecord run, IEnumerable<RunRecord> history, DateTime nowUtc, IReadOnlyCollection<string>? places = null)
    {
        if (run.Kind is not (RunKind.Check or RunKind.Prune) || !MaintenanceHasResult(run)) return false;
        var earlier = history
            .Where(r => r.Id != run.Id && SameMaintenance(r, run) && MaintenanceHasResult(r) && r.EndedUtc <= run.EndedUtc)
            .OrderBy(r => r.EndedUtc);
        // Where it fails now ("" when a record doesn't say where), and when that was last told.
        var failing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        DateTime? told = null;
        foreach (var r in earlier)
        {
            Count(r);
            if (failing.Count == 0) told = null;
            else if (r.Notified && MaintenanceNeedsYou(r)) told = r.EndedUtc;
        }
        if (MaintenanceNeedsYou(run)) return !(told > nowUtc - MaintenanceRepeatQuiet);
        Count(run);
        if (places is not null) failing.RemoveWhere(p => p.Length > 0 && !places.Contains(p, StringComparer.OrdinalIgnoreCase));
        return told is not null && failing.Count == 0;

        void Count(RunRecord r)
        {
            var needsYou = MaintenanceNeedsYou(r);
            if (r.Cells.Count == 0 && !needsYou) failing.Clear();
            if (!needsYou) failing.Remove("");
            var here = r.Cells.GroupBy(c => MaintenancePlace(c.DestinationName, c.StorageName), StringComparer.OrdinalIgnoreCase).ToList();
            var bad = here.Where(g => g.Any(c => c.Status is BackupRunStatus.Warning or BackupRunStatus.Failed)).Select(g => g.Key).ToList();
            failing.ExceptWith(here.Where(g => g.All(c => c.Status == BackupRunStatus.Success)).Select(g => g.Key));
            failing.UnionWith(bad);
            if (needsYou && bad.Count == 0) failing.Add("");
        }
    }

    /// <summary>A destination of a check or cleanup, as its record names it.</summary>
    internal static string MaintenancePlace(string destinationName, string storageName) => Backup.TargetKey(destinationName, storageName);

    private List<string>? PlacesOf(string backupId) => _config.Current.Backups.FirstOrDefault(b => b.Id == backupId)?.Targets
        .Select(t => MaintenancePlace(_config.Current.Destinations.FirstOrDefault(d => d.Id == t.DestinationId)?.Name ?? "(missing)", t.StorageName)).ToList();

    /// <summary>Marks a check or cleanup that is to tell you, before it is
    /// saved; <see cref="SendMaintenanceAlertAsync"/> tells once it is.</summary>
    private void DecideMaintenanceAlert(RunRecord run)
    {
        try { run.Notified = ShouldTellMaintenance(run, _logs.LoadHistoryByBackupId(run.BackupId), DateTime.UtcNow, PlacesOf(run.BackupId)); }
        catch (Exception ex)
        {
            // Without the history, a failure still tells: better twice than never.
            _log.Warning(ex, "Could not read the history to decide whether {Backup}'s check or cleanup tells you", run.BackupName);
            run.Notified = MaintenanceNeedsYou(run) && MaintenanceHasResult(run);
        }
    }

    /// <summary>Tells you a check or cleanup failed or needs attention, or
    /// passes again, through the channels chosen under Failures and warnings
    /// in Settings (U422). Only a run <see cref="DecideMaintenanceAlert"/> marked.</summary>
    internal async Task SendMaintenanceAlertAsync(Backup backup, RunRecord run, string action)
    {
        if (!run.Notified) return;
        try
        {
            backup = _config.Current.Backups.FirstOrDefault(b => b.Id == backup.Id) ?? backup;
            var cleanup = run.Kind == RunKind.Prune;
            var name = cleanup ? "cleanup" : action;
            string verdict, detail;
            NotificationSeverity severity;
            if (!MaintenanceNeedsYou(run))
            {
                verdict = cleanup ? "works again" : "passes again";
                severity = NotificationSeverity.Success;
                detail = run.Summary;
            }
            else
            {
                var failed = run.Status == BackupRunStatus.Failed;
                verdict = failed ? "FAILED" : "needs attention";
                severity = failed ? NotificationSeverity.Failure : NotificationSeverity.Warning;
                var first = run.Errors.FirstOrDefault() ?? run.Warnings.FirstOrDefault();
                detail = first is null
                    ? $"{run.Summary}\nOpen Backspace → Activity & logs for details."
                    : $"{first}\nOpen Backspace → Activity & logs for details.";
                if (detail.Length > 350) detail = detail[..347] + "...";
            }
            var title = $"Backspace: «{backup.Name}» {name} {verdict}";
            await TellAsync(backup, run, title, detail, severity, _config.Current.Notifications.OnFailure,
                OpenRunOnClick(backup.Id, run.Id), cleanup ? "cleanup" : "check").ConfigureAwait(false);
        }
        catch (Exception ex) { _log.Warning(ex, "Could not tell about {Action} of {Backup}", action, backup.Name); }
    }

    /// <summary>Clicking the notification opens Backups → Activity &amp; logs
    /// on that exact run, even when a newer run finished before the click,
    /// and brings the window forward.</summary>
    private Action OpenRunOnClick(string backupId, string runId) => () =>
    {
        AppNavigator.OpenRun(backupId, runId);
        try
        {
            if (Avalonia.Application.Current is App app)
                app.RestoreMainWindow();
            else if (Avalonia.Application.Current?.ApplicationLifetime
                is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime l
                && l.MainWindow is { } mw)
            {
                // Bring the main window to the foreground so the user
                // actually sees the tab swap. WindowState = Normal handles
                // a minimized window; Activate pulls it forward.
                if (mw.WindowState == Avalonia.Controls.WindowState.Minimized)
                    mw.WindowState = Avalonia.Controls.WindowState.Normal;
                mw.Show();
                mw.Activate();
            }
        }
        catch (Exception ex) { _log.Warning(ex, "Click-to-logs handler threw"); }
    };

    private void UpdateBackupLastRun(Backup backup, RunRecord record)
    {
        // UpdateQuiet (NOT Update) — Config.Changed fanout is redundant
        // here because BackupsViewModel.OnRunEnded already handles the
        // per-card update directly off the orchestrator's RunEnded
        // event. Without the suppression, every run-completion fired
        // both events and forced a full Refresh on every subscribed VM
        // (Backups, Destinations, Logs, Restore) for state they had no
        // reason to re-read. The save still happens atomically under
        // the gate; only the broadcast is skipped.
        // Read the per-source size hints the progress service captured
        // from BACKUP_STATS lines BEFORE the run-finished purge clears
        // them. We persist them on the Backup so the BackupCard's
        // sources column can render "C:\Apps (1.2 GB)" inline next to
        // each path even after the run is long done. The user reported:
        // "in the sources column, once a successful backup has been
        // completed, after each Path it should indicate the size of
        // the source within parentheses" — surfaced from the figure
        // restic reports at completion.
        //
        // Only mutate on Success / Warning runs: a Failed/Skipped run
        // either never finished a backup phase or never reached
        // BACKUP_STATS, so any size hint would be stale or partial.
        Dictionary<string, long>? freshSizes = null;
        if (record.Status is BackupRunStatus.Success or BackupRunStatus.Warning)
        {
            try
            {
                var snap = _progress.Snapshot(backup.Id);
                if (snap is not null && snap.SourceWeightBytes.Count > 0)
                {
                    freshSizes = new Dictionary<string, long>(DownloadsRelocation.PathComparer);
                    foreach (var (path, bytes) in snap.SourceWeightBytes)
                        if (bytes > 0) freshSizes[path] = bytes;
                }
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "Reading per-source size snapshot threw for {Name}", backup.Name);
            }
        }

        var tookFirstSlot = false;
        _config.UpdateQuiet(cfg =>
        {
            var b = cfg.Backups.FirstOrDefault(x => x.Id == backup.Id);
            if (b is null) return;
            // A run you stopped is not an outcome: the last completed run
            // keeps standing for the backup's status (U242, U413).
            if (!RunLifecycle.IsOutcome(RunLifecycle.StateOf(record))) return;
            b.LastRunStartUtc = record.StartedUtc;
            b.LastRunEndUtc = record.EndedUtc;
            b.LastRunStatus = record.Status;
            b.LastRunSummary = record.Summary;
            // Auto-reset the grace-period clock on every healthy run.
            // Skipped runs produce warning notifications after grace.
            // Without this reset, the clock
            // would only ever count UP, and a backup that ran cleanly
            // for 6 months then went offline for a weekend would have
            // its grace measured from CreatedUtc (or the last manual
            // reset) instead of "last time we knew this was working".
            // A completed run with warnings can still count. Partial coverage
            // from a skipped destination/source or cancellation cannot reset
            // the date of the last complete backup.
            if ((record.Status is BackupRunStatus.Success or BackupRunStatus.Warning) && !HasIncompleteBackupCoverage(backup, record))
            {
                // The first complete backup, run before the schedule's first
                // time that day, is that run (U350).
                if (b.LastSuccessUtc is null && record.Kind == RunKind.Backup
                    && b.Schedule.TakeFirstSlot(record.StartedUtc.ToLocalTime()))
                {
                    tookFirstSlot = true;
                    _log.Information("{Name}: its first backup stands for today's scheduled run; next on {Next:yyyy-MM-dd}", b.Name, b.Schedule.StartDate);
                }
                b.LastSuccessUtc = record.EndedUtc ?? DateTime.UtcNow;
            }
            if (freshSizes is not null)
            {
                foreach (var (path, bytes) in freshSizes)
                    b.SourceLastSizeBytes[path] = bytes;
                // Drop entries for paths the user has since removed
                // from the backup so the card never shows phantom
                // sizes for paths that aren't in the source list.
                var live = new HashSet<string>(b.SourcePaths, DownloadsRelocation.PathComparer);
                var stale = b.SourceLastSizeBytes.Keys.Where(k => !live.Contains(k)).ToList();
                foreach (var k in stale) b.SourceLastSizeBytes.Remove(k);
            }
        });
        // The schedulers (this window's and the service's) and the card's
        // "Next" read the moved calendar.
        if (tookFirstSlot) _config.Save();
    }

    /// <summary>Everything that ran succeeded; the rest waits for the network (U226).</summary>
    internal static bool OnlyWaits(RunRecord record) => record.OnlyWaits();

    private static bool HasIncompleteBackupCoverage(Backup backup, RunRecord record) =>
        record.Kind == RunKind.Backup && (record.Cells.Any(c => c.Status == BackupRunStatus.Skipped)
            || record.Cells.Count > 0 && record.Cells.Count < backup.SourcePaths.Count * DistinctTargets(backup.Targets).Count);

    internal static string BuildSummary(RunRecord r, string? orchestratorCancelReason = null,
        Backup? backup = null, AppConfig? config = null)
    {
        var d = (r.EndedUtc ?? DateTime.UtcNow) - r.StartedUtc;
        var dur = HumanFormat.Duration(d);
        if (r.Status == BackupRunStatus.Skipped)
        {
            // Pick the most informative cell summary as the run-level
            // skip reason — every Skipped cell carries a precise reason
            // (manual stop, metered network, drive unplugged, etc.) set
            // by the cell loop. Falls back to the orchestrator's recorded
            // CancelReason when no cell ran (early Stop, metered-watchdog
            // before the first cell). Without that fallback an early
            // Stop produced a generic "Skipped in {dur}" line that hid
            // which actor cancelled the run.
            var cellReason = r.Cells
                .Where(c => c.Status == BackupRunStatus.Skipped && !string.IsNullOrWhiteSpace(c.Summary))
                .Select(c => c.Summary)
                .FirstOrDefault();
            var reason = !string.IsNullOrWhiteSpace(cellReason)
                ? cellReason
                : (string.IsNullOrWhiteSpace(orchestratorCancelReason) ? null : orchestratorCancelReason);
            if (string.IsNullOrEmpty(reason))
                return $"Skipped after {dur}";

            // Fold redundant phrasing so the row doesn't read
            // "Skipped · Manually skipped · skipped after 5s" — the
            // user reported three different "skipped" tokens stacking
            // up. Strip a leading "Manually skipped"/"Skipped"/etc.
            // and keep the remaining context (e.g. the cause) before
            // the duration. Examples:
            //   "Manually skipped"          → "Manually skipped after 5s"
            //   "Skipped — drive unplugged" → "Skipped — drive unplugged · 5s"
            //   "Network became metered"    → "Network became metered · skipped after 5s"
            // We only collapse when the reason already contains
            // "skipped" (case-insensitive) — otherwise the cell-level
            // reason has its own vocabulary and we still need to spell
            // out that the run was skipped.
            var trimmedReason = reason.TrimEnd('.', ' ', '·');
            var saysSkipped = trimmedReason.Contains("skipped", StringComparison.OrdinalIgnoreCase)
                || trimmedReason.StartsWith("Stopped", StringComparison.OrdinalIgnoreCase) // "Stopped after 1h 35m"
                || trimmedReason.StartsWith("Interrupted", StringComparison.OrdinalIgnoreCase); // resumed later (U131)
            var baseSummary = saysSkipped
                ? $"{trimmedReason} after {dur}"
                : $"{trimmedReason} · skipped after {dur}";
            // Cross-reference the "Locate moved repository" editor flow
            // when the conditions match: backup has previously succeeded
            // (so "this used to work" suggests something moved, vs. a
            // never-run backup that's just freshly mis-configured) AND
            // at least one Skipped cell's destination is a local-like
            // kind where the button is available. Cloud kinds get a
            // different recovery path (Subpath edit + re-auth) and
            // shouldn't be told to look for a button that isn't there
            // for them.
            var hint = LocateMovedHintIfApplicable(r, backup, config);
            return hint is null ? baseSummary : $"{baseSummary}. {hint}";
        }
        var parts = new List<string>();
        if (r.BytesUploaded > 0) parts.Add($"{HumanFormat.Size(r.BytesUploaded)} uploaded");
        if (r.FilesNew + r.FilesModified + r.FilesRemoved > 0)
            parts.Add($"{r.FilesNew} new / {r.FilesModified} mod / {r.FilesRemoved} rem");
        if (r.Errors.Count > 0)    parts.Add(r.Errors.Count == 1 ? "1 error" : $"{r.Errors.Count} errors");
        // Network destinations waiting for the network say which and why
        // (U226): "Google Drive waits for an unmetered connection".
        var waiting = r.Cells.Where(c => c.WaitingFor is not null).ToList();
        foreach (var group in waiting.GroupBy(c => c.WaitingFor))
        {
            var names = string.Join(", ", group.Select(c => c.DestinationName).Distinct());
            parts.Add(names + (group.Key switch
            {
                "unmetered" => " waits for an unmetered connection",
                "connection" => " waits for a network connection",
                _ => " couldn't be reached; tried again when the network changes",
            }));
        }
        var warnings = r.Warnings.Count(w => !waiting.Any(c => w.Contains("→ " + c.DestinationName + "] skipped", StringComparison.Ordinal)));
        if (warnings > 0)  parts.Add(warnings == 1 ? "1 warning" : $"{warnings} warnings");
        // No-op success runs (everything already up-to-date — no
        // bytes uploaded, no file changes) used to surface as
        // "in 6m 10s", which the BackupCard rendered as
        // "LAST in 6m 10s" — reads confusingly since "LAST" is the
        // row label not the verb. The user explicitly asked for
        // "LAST Completed in 4m 10s" instead. Skipped runs already
        // get their own "Manually skipped after Xs" phrasing in the
        // branch above; here we cover the success-no-op case
        // symmetrically. Runs that DID upload or change files keep
        // the bare "in {dur}" suffix because the leading parts
        // already describe what happened.
        // The time it worked, not the time it waited for another backup to
        // finish (U173: local_d read "in 1h 01m" for 10 minutes of work
        // after 51 minutes queued). The wait is said apart, for the hover.
        var worked = HumanFormat.Duration(r.WorkingTime(DateTime.UtcNow));
        parts.Add(parts.Count == 0 ? $"Completed in {worked}" : $"in {worked}");
        if (r.QueuedFor >= TimeSpan.FromMinutes(1)) parts.Add($"waited {HumanFormat.Duration(r.QueuedFor)}");
        // Skipped quietly by the engine, so said here (U168).
        if (CloudFileBehavior.SkippedPhrase(r.CloudOnlySkipped) is { } cloud) parts.Add(cloud);
        return string.Join(" · ", parts);
    }

    /// <summary>
    /// Returns the "Locate moved repository" cross-reference hint to
    /// append to a Skipped run summary, or null if it shouldn't be
    /// shown. The hint only applies when (a) the backup has previously
    /// succeeded (so this WAS working and now isn't — most likely the
    /// destination was relocated), (b) at least one skipped cell's
    /// destination is local-like (LocalFolder / ExternalDrive /
    /// NetworkShare), since cloud kinds don't have the Locate moved
    /// affordance. Null-tolerant on backup / config so existing
    /// callers that don't supply them get the legacy plain summary.
    /// </summary>
    internal static string? LocateMovedHintIfApplicable(RunRecord r, Backup? backup, AppConfig? config)
    {
        if (backup is null || config is null) return null;
        if (backup.LastSuccessUtc is null) return null;
        // At least one Skipped cell on a local-like destination — the
        // user has to be able to see the button to be told to use it.
        // Match by (DestinationId, StorageName) via the backup's own
        // Targets list rather than CellOutcome.DestinationName, which
        // is a free-text label the user can rename AND which collides
        // when two destinations happen to share a display name (real
        // case: "Backups" used for both a local USB and an S3 bucket).
        // The cell loop stamps DestinationName + StorageName on every
        // CellOutcome; we use that pair to look up the canonical id
        // in the backup's Targets, then resolve to the live config
        // entry.
        foreach (var cell in r.Cells)
        {
            if (cell.Status != BackupRunStatus.Skipped) continue;
            var reason = cell.Summary ?? "";
            if (reason.Contains("cancel", StringComparison.OrdinalIgnoreCase)
                || reason.Contains("manually", StringComparison.OrdinalIgnoreCase)
                || reason.Contains("metered", StringComparison.OrdinalIgnoreCase)
                || reason.Contains("stopped", StringComparison.OrdinalIgnoreCase)
                || reason.Contains("interrupted", StringComparison.OrdinalIgnoreCase)) continue;
            // Walk the backup's Targets and resolve each into a live
            // Destination, then accept the match ONLY if the resolved
            // destination's display name matches the cell's recorded
            // DestinationName. Round-2 review caught the previous
            // FirstOrDefault(StorageName) shape: with two targets both
            // using StorageName="default" (the very common case), the
            // wrong target won every time and the hint surfaced
            // against a still-mounted local drive when the actually-
            // missing destination was a different target. Matching on
            // (StorageName + display-name) closes the gap — the cell
            // outcome carries both, so a unique pair almost always
            // exists even when two destinations share a Name.
            Destination? resolved = null;
            foreach (var target in backup.Targets)
            {
                if (!string.Equals(target.StorageName, cell.StorageName, StringComparison.OrdinalIgnoreCase))
                    continue;
                var dest = config.Destinations.FirstOrDefault(d =>
                    string.Equals(d.Id, target.DestinationId, StringComparison.Ordinal));
                if (dest is null) continue;
                if (!string.Equals(dest.Name, cell.DestinationName, StringComparison.Ordinal)) continue;
                resolved = dest;
                break;
            }
            if (resolved is null)
            {
                // Target row was deleted mid-run (user editing
                // Targets while a backup is in flight). Fall back to
                // matching by cell.DestinationName alone — BUT only
                // when the resolution is unambiguous (exactly one
                // destination has this name). Round-5 review caught
                // that round-4's fallback re-introduced the round-2
                // collision: two destinations sharing a Name (real
                // case: "Backups" for both a local USB and an S3
                // bucket) → FirstOrDefault returned the wrong one
                // and the hint surfaced against the wrong kind.
                // Skipping the hint when ambiguous is strictly safer
                // than guessing wrong.
                var byName = config.Destinations
                    .Where(d => string.Equals(d.Name, cell.DestinationName, StringComparison.Ordinal))
                    .Take(2)
                    .ToList();
                if (byName.Count != 1) continue;
                resolved = byName[0];
            }
            // An external drive that is simply unplugged has not moved: its
            // backup runs again once it is connected (U061, 1 November 2026).
            if (resolved.Kind == DestinationKind.ExternalDrive && cell.Status == BackupRunStatus.Skipped
                && VolumeDetector.Check(resolved.ExpectedDriveLetter, resolved.ExpectedVolumeLabel).Verdict == VolumeDetector.Verdict.DriveNotAttached)
                return "connect the drive and this backup runs at its next scheduled time";
            if (resolved.Kind == DestinationKind.LocalFolder
                || resolved.Kind == DestinationKind.ExternalDrive
                || resolved.Kind == DestinationKind.NetworkShare)
            {
                return "if you've moved this backup folder, use Destinations → Edit → Locate moved repository to repoint it";
            }
        }
        return null;
    }

    internal static string BuildEmailBody(Backup b, RunRecord r, bool details = false)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Backup:   {b.Name}");
        // A check or cleanup says which (U422).
        if (r.Kind == RunKind.Prune) sb.AppendLine("Task:     Cleanup");
        else if (r.Kind == RunKind.Check)
            sb.AppendLine($"Task:     {b.Checks.FirstOrDefault(c => c.Id == r.CheckId)?.Title ?? (r.CheckKind is { } kind ? BackupCheck.Name(kind) : "Check")}");
        if (b.SourcePaths.Count == 1)
        {
            sb.AppendLine($"Source:   {b.SourcePaths[0]}");
        }
        else
        {
            sb.AppendLine($"Sources:  {b.SourcePaths.Count}");
            foreach (var s in b.SourcePaths) sb.AppendLine($"            {s}");
        }
        sb.AppendLine($"Machine:  {Environment.MachineName}");
        sb.AppendLine($"Started:  {r.StartedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        if (r.EndedUtc is DateTime e) sb.AppendLine($"Ended:    {e.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Status:   {r.Status}");
        sb.AppendLine($"Summary:  {r.Summary}");
        foreach (var note in r.Notes ?? []) sb.AppendLine($"Note:     {note}");

        // Per-cell breakdown — for a multi-source or multi-target
        // backup this is where the user actually learns what happened.
        if (r.Cells.Count > 1)
        {
            sb.AppendLine();
            sb.AppendLine("Details by source × destination:");
            foreach (var c in r.Cells)
            {
                // Path.GetFileName returns "" for a drive root like
                // "C:\" (TrimEnd → "C:" → GetFileName("C:") → ""). Use
                // the trimmed full path as the fallback so the email
                // renders "[Status   ] C: → Dest" instead of
                // "[Status   ]   → Dest" — the previous `??` over the
                // non-nullable GetFileName return was dead code.
                var trimmedSrc = c.SourcePath.TrimEnd('\\', '/');
                var srcLabel = Path.GetFileName(trimmedSrc);
                if (string.IsNullOrEmpty(srcLabel)) srcLabel = trimmedSrc;
                if (string.IsNullOrEmpty(srcLabel)) srcLabel = c.SourcePath;
                var line = $"  [{c.Status,-8}] {srcLabel} → {c.DestinationName}";
                if (c.AttemptsMade > 1) line += $" (after {c.AttemptsMade} attempts)";
                if (!string.IsNullOrWhiteSpace(c.Summary)) line += $": {c.Summary}";
                sb.AppendLine(line);
                if (!string.IsNullOrWhiteSpace(c.LastError))
                    sb.AppendLine($"             error: {c.LastError}");
            }
        }

        if (r.Errors.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Errors:");
            foreach (var l in r.Errors) sb.AppendLine("  " + l);
        }
        if (r.Warnings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Warnings:");
            foreach (var l in r.Warnings) sb.AppendLine("  " + l);
        }
        // What went wrong, when you chose to be told (U419).
        if (details && r.Status is BackupRunStatus.Warning or BackupRunStatus.Failed && EmailDetails.Text(r) is { } told)
        {
            sb.AppendLine();
            sb.AppendLine(told);
        }
        sb.AppendLine();
        sb.AppendLine($"Full log: {r.LogPath}");
        return sb.ToString();
    }
}
