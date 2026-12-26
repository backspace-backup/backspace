using System;
using System.Collections.Generic;
using Backspace.Models;
using Backspace.Services;
using Backspace.Localization;

namespace Backspace.ViewModels;

/// <summary>What a card shows that decides the Backups tab's banner: its
/// Backup health tone, its last run as shown, and whether a scheduled run was
/// missed.</summary>
/// <param name="NeverBackedUp">Nothing stored a day after the backup was made (U257).</param>
/// <param name="ChecksPending">A check has not passed yet (U283).</param>
/// <param name="CompletedStatus">While it runs, the result of its last completed run (U379).</param>
/// <param name="HistoryUnread">Its history is still being read, or can't be: its last run is not known (U433).</param>
/// <param name="NoDestination">Its last destination was removed: it can't run (U445).</param>
internal sealed record CardHealth(string? CheckTone, BackupRunStatus RunStatus, DateTime? RunEndUtc, bool Missed, bool NeverBackedUp = false, bool ChecksPending = false,
    bool FirstBackupUnfinished = false, BackupRunStatus? CompletedStatus = null, bool HistoryUnread = false,
    bool NoDestination = false);

/// <summary>A backup the banner names, with its pill's tone and why.</summary>
internal sealed record HealthAffected(Backup Backup, string Tone, string Reason, bool Check = false);

/// <summary>
/// The Backups tab's banner, computed once for the tab and the tray menu
/// (U258, owner 28 November 2026: "is it normal the context menu doesn't
/// reflect the health status issue?" The menu said "Not backed up yet" while
/// the tab said "2 backups need attention" for a failed restore check).
/// </summary>
internal sealed record BackupHealthSummary(string Class, string Headline, string Detail, IReadOnlyList<HealthAffected> Affected)
{
    public static BackupHealthSummary Compute(IReadOnlyCollection<Backup> backups, Func<Backup, CardHealth> card, DateTime nowUtc)
    {
        if (backups.Count == 0) return new("idle", "", "", []);
        var failed = new List<Backup>();
        var failedTestRestores = 0;
        var failedChecks = 0;
        var failedRuns = 0;
        var warned = new List<Backup>();
        var incompleteChecks = 0;
        var missedRuns = 0;
        var notBackedUp = 0;
        var noDestination = 0;
        var reasons = new Dictionary<string, string>();
        var checks = new HashSet<string>();
        var loadingChecks = 0;
        var runningCount = 0;
        var skipped = new List<Backup>();
        var neverRun = new List<Backup>();
        var unfinished = new HashSet<string>();
        var okCount = 0;
        DateTime? mostRecent = null;
        DateTime? lastSuccess = null;
        foreach (var b in backups)
        {
            var facts = card(b);
            var checkTone = facts.CheckTone;
            var runStatus = facts.RunStatus;
            // A backup running now keeps its last completed result until the run
            // ends (U379, owner 11 December 2026: after an update local_c ran again
            // and the banner said "All 2 backups are healthy" of 3, though its last
            // run had warnings). Only a run with nothing completed before stays out.
            if (runStatus == BackupRunStatus.Running)
            {
                runningCount++;
                runStatus = facts.CompletedStatus is BackupRunStatus.Success or BackupRunStatus.Warning or BackupRunStatus.Failed
                    ? facts.CompletedStatus.Value : BackupRunStatus.Running;
            }
            if (runStatus == BackupRunStatus.Failed) failedRuns++;
            if (checkTone == "fail"
                && !(b.LastVerifyUtc is not null && b.LastVerifyPass == false))
            {
                failed.Add(b);
                failedChecks++;
                checks.Add(b.Id);
                reasons[b.Id] = Tr.Get("Code_Health_ASavedCheckIsFailing");
            }
            // Only when the card says a check is failing: a saved restore result
            // the card does not count (one that could not reach its destination,
            // U287) is not a failure.
            else if (checkTone == "fail" && b.LastVerifyUtc is DateTime verifiedAt && b.LastVerifyPass == false)
            {
                // A later successful backup does not prove that recovery works.
                // Keep the warning until a Test restore succeeds. Cancellation
                // preserves the previous completed verification result.
                failed.Add(b);
                failedTestRestores++;
                checks.Add(b.Id);
                reasons[b.Id] = Tr.Get("Code_Health_ItsRestoreCheckFailed");
                if (mostRecent is null || verifiedAt > mostRecent) mostRecent = verifiedAt;
            }
            else if (facts.NoDestination && runStatus != BackupRunStatus.Failed)
            {
                // Its last backup may have gone well: there won't be another.
                warned.Add(b);
                noDestination++;
                reasons[b.Id] = Tr.Get("Code_Health_ItHasNoDestination");
            }
            else if (checkTone == "stale" && runStatus != BackupRunStatus.Failed)
            {
                // A cancelled, overdue or unreadable check is not an all-clear.
                // Keep one affected entry per backup and preserve run failures
                // as the higher-severity result.
                warned.Add(b);
                incompleteChecks++;
                checks.Add(b.Id);
                reasons[b.Id] = facts.HistoryUnread ? Tr.Get("Code_BackupCard_HistoryCouldNotBeRead") : facts.ChecksPending ? Tr.Get("Code_Health_NotEveryCheckHasPassed") : Tr.Get("Code_Health_ACheckIsIncompleteOverdue");
            }
            else switch (runStatus)
            {
                case BackupRunStatus.Failed:  failed.Add(b);  reasons[b.Id] = Tr.Get("Code_Health_ItsLastRunFailed"); break;
                case BackupRunStatus.Warning: warned.Add(b);  reasons[b.Id] = Tr.Get("Code_Health_ItsLastRunFinishedWith"); break;
                // Not known yet is not "hasn't run yet" (U433).
                case BackupRunStatus.NeverRun when facts.HistoryUnread: loadingChecks++; break;
                // Never backed up a day after it was made (U257): orange, whatever its skips.
                case BackupRunStatus.NeverRun or BackupRunStatus.Skipped when facts.NeverBackedUp:
                    warned.Add(b); notBackedUp++; reasons[b.Id] = Tr.Get("Code_Health_ItHasNotBeenBacked"); break;
                case BackupRunStatus.Skipped: skipped.Add(b); reasons[b.Id] = Tr.Get("Code_Health_ItsLastRunWasSkipped"); break;
                case BackupRunStatus.Success when facts.Missed:
                    // Its tile is orange (U265): the banner cannot say all is well.
                    warned.Add(b); missedRuns++; reasons[b.Id] = Tr.Get("Code_Health_AScheduledBackupWasMissed"); break;
                case BackupRunStatus.Success:
                    if (checkTone == "loading") loadingChecks++; else okCount++;
                    break;
                // Running backups are mid-flight: the card's live progress is
                // the signal, not the banner. Counted so the all-ok branch
                // does not say "All 0 backups are healthy".
                case BackupRunStatus.Running: break;
                default:
                    neverRun.Add(b);
                    if (facts.FirstBackupUnfinished) unfinished.Add(b.Id);
                    break;
            }
            if (facts.RunEndUtc is DateTime t && (mostRecent is null || t > mostRecent)) mostRecent = t;
            if (runStatus == BackupRunStatus.Success && facts.RunEndUtc is DateTime ok && (lastSuccess is null || ok > lastSuccess)) lastSuccess = ok;
        }

        // A backup running now is the latest activity (4 November 2026: the
        // banner said "Last activity: 19m ago" while local_c was running).
        var ago = runningCount > 0 ? Tr.Get("Code_BackupHealthSummary_Now") : mostRecent is DateTime when ? Tr.Shown(HumanFormat.Ago(when, nowUtc)) : Tr.Get("Code_BackupHealthSummary_Never");
        var affectedList = new List<HealthAffected>();
        string Reason(Backup b) => reasons.TryGetValue(b.Id, out var why) ? why : "";
        // Headlines are count-based only: the pills name the backups (owner:
        // "include backup names exactly once in this card, and as clickable pills").
        if (failed.Count > 0)
        {
            // As for warnings (U199): one kind of problem says what it is;
            // several, or a check, say only how many backups need attention,
            // counting every pill, and each pill's hover says why (U214).
            var affected = failed.Count + warned.Count + skipped.Count;
            var others = warned.Count + skipped.Count;
            string headline, detail;
            if (failedChecks > 0 || others > 0 || failedRuns > 0 && failedTestRestores > 0)
            { headline = Tr.Plural("Code_Health_BackupsNeedAttention", affected); detail = ""; }
            else if (failedTestRestores > 0)
            { headline = Tr.Plural("Code_Health_RestoreCheckFailedForBackups", failed.Count); detail = Tr.Format("Code_Health_LastActivity", ago); }
            else
            {
                headline = failed.Count == 1
                    ? Tr.Get("Code_Health_N1BackupFailedOnIts")
                    : Tr.Format("Code_Health_BackupsFailedOnTheirLast", failed.Count);
                detail = Tr.Format("Code_Health_LastActivity", ago);
            }
            foreach (var b in failed) affectedList.Add(new(b, "fail", Reason(b), checks.Contains(b.Id)));
            foreach (var b in warned) affectedList.Add(new(b, "warn", Reason(b), checks.Contains(b.Id)));
            foreach (var b in skipped) affectedList.Add(new(b, "skipped", Reason(b)));
            return new("fail", headline, detail, affectedList);
        }
        if (warned.Count > 0 || skipped.Count > 0)
        {
            // Several kinds of problem, or a check: "N backups need attention"
            // and the pills, each saying why on hover (U199).
            var warnedRuns = warned.Count - incompleteChecks - missedRuns - notBackedUp - noDestination;
            var kinds = (incompleteChecks > 0 ? 1 : 0) + (warnedRuns > 0 ? 1 : 0) + (skipped.Count > 0 ? 1 : 0) + (missedRuns > 0 ? 1 : 0) + (notBackedUp > 0 ? 1 : 0) + (noDestination > 0 ? 1 : 0);
            var generic = kinds > 1 || incompleteChecks > 0 || missedRuns > 0 || notBackedUp > 0 || noDestination > 0;
            string headline;
            if (generic)
            {
                var affected = warned.Count + skipped.Count;
                headline = Tr.Plural("Code_Health_BackupsNeedAttention", affected);
            }
            else if (warned.Count > 0)
                headline = Tr.Plural("Code_Health_BackupsFinishedWithWarnings", warned.Count);
            else
                headline = Tr.Plural("Code_Health_BackupsWereSkippedOnTheir", skipped.Count);
            foreach (var b in warned) affectedList.Add(new(b, "warn", Reason(b), checks.Contains(b.Id)));
            foreach (var b in skipped) affectedList.Add(new(b, "skipped", Reason(b)));
            return new("warn", headline, generic ? "" : Tr.Format("Code_Health_LastActivity", ago), affectedList);
        }
        if (neverRun.Count > 0)
        {
            // A first backup cut short after a source (U344) has run, but
            // has not finished: it resumes at its next run.
            foreach (var b in neverRun) affectedList.Add(new(b, "idle", unfinished.Contains(b.Id) ? Tr.Get("Code_Health_ItsFirstBackupHasntFinished") : Tr.Get("Code_Health_ItHasntRunYet")));
            var headline = unfinished.Count == neverRun.Count
                ? (Tr.Plural("Code_Health_BackupsHaventFinishedTheirFirst", neverRun.Count))
                : Tr.Plural("Code_Health_BackupsHaventRunYet", neverRun.Count);
            return new("idle", headline,
                Tr.Format("Code_Health_LastActivity", ago), affectedList);
        }
        if (loadingChecks > 0)
            return new("idle", Tr.Get("Code_Health_ReadingBackupHealth"), Tr.Get("Code_Health_CheckingSavedResultsBeforeShowing"), []);
        if (okCount > 0)
            // The last run that succeeded, not the one under way (U379: it said "now" while one ran).
            return new("ok", Tr.Plural("Code_Health_AllBackupsAreHealthy", okCount),
                Tr.Format("Code_Health_LastSuccessfulRun", (lastSuccess is DateTime success ? Tr.Shown(HumanFormat.Ago(success, nowUtc)) : ago)), []);
        // Only running backups: the cards' live progress is the signal.
        return new("idle", "", "", []);
    }
}
