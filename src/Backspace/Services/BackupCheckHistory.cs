using System;
using System.Collections.Generic;
using System.Linq;
using Backspace.Models;

namespace Backspace.Services;

/// <param name="Took">How long the check took, when it ran on its own: a
/// check inside a backup run has no time of its own.</param>
public sealed record BackupCheckEntry(string RunId, DateTime When, BackupRunStatus Status,
    CheckDepth Depth, string Summary, TimeSpan? Took = null)
{
    public string Scope => BackupCheckHistory.Describe(Depth);
    /// <summary>A restore check's choices, when its record kept them: Retry
    /// runs exactly this check again (U413).</summary>
    public TestRestoreOptions? Options { get; init; }
    /// <summary>What it found at each destination it checked, by
    /// <see cref="Backup.TargetKey"/>; null when its record doesn't say: its
    /// result then stands for all of them.</summary>
    internal IReadOnlyDictionary<string, BackupRunStatus>? At { get; init; }

    /// <summary>Its result at one destination; null when it didn't check it.</summary>
    internal BackupRunStatus? StatusAt(string place) => At is null ? Status : At.TryGetValue(place, out var at) ? at : null;

    /// <summary>The backup's destinations a failed check failed at; empty when
    /// it is not known, or none of them is the backup's any more.</summary>
    internal IReadOnlyList<string> FailedAt(Backup backup)
    {
        if (At is null) return [];
        var places = BackupCheckHistory.Places(backup);
        var said = At.Any(a => a.Value == BackupRunStatus.Failed);
        return places.Where(p => said ? StatusAt(p) == BackupRunStatus.Failed : StatusAt(p) is null).ToList();
    }
}

/// <summary>What a backup's checks say, in one word (U445).</summary>
public enum CheckStanding { None, NotYet, Passed, Failed, Incomplete, Overdue }

/// <param name="Kinds">One line per check of the backup, with its latest
/// result: "Structure check + data sample · passed 2 d ago" (U179).</param>
public sealed record BackupCheckState(string Label, string Tone, string Scope, string Details)
{
    public IReadOnlyList<string> Kinds { get; init; } = [];
    /// <summary>Under a check you stopped: the last completed one (U242).</summary>
    public string Completed { get; init; } = "";
    /// <summary>The tone of <see cref="Completed"/>, for its icon.</summary>
    public string CompletedTone { get; init; } = "";
    /// <summary>What the label says, without the check's name, for a row of
    /// the list of backups (U445).</summary>
    public CheckStanding Standing { get; init; } = CheckStanding.NotYet;
    /// <summary>When the check <see cref="Standing"/> speaks of ended.</summary>
    public DateTime? StandingUtc { get; init; }
    /// <summary>The newest check was stopped by you: its line shows the stop icon.</summary>
    public bool StoppedByYou { get; init; }
    /// <summary>The failed check the tile shows (U281): what Retry runs again
    /// and whose log View logs opens. Null unless the tone is "fail".</summary>
    public BackupCheckEntry? Failed { get; init; }
    /// <summary>A check of the backup has not passed yet (U283).</summary>
    public bool Pending { get; init; }
}

/// <summary>Uses saved observations, never infers old check depth from current settings.</summary>
public static class BackupCheckHistory
{
    /// <summary>How long after the first backup every check should have
    /// passed once before the tile turns orange (U283).</summary>
    internal static readonly TimeSpan FirstChecksDue = TimeSpan.FromHours(24);

    public static string Describe(CheckDepth depth) => depth switch
    {
        CheckDepth.RepositoryStructure => "Structure check · stored data not read",
        CheckDepth.SavedDataSample => "Data check · a sample of the stored data read and checked, with the structure",
        CheckDepth.AllData => "Data check (all data) · all stored data read and checked",
        CheckDepth.RestoreSample => "Restore check · files rebuilt from the latest backup",
        CheckDepth.RestoreAllFiles => "Restore check (all files) · every file rebuilt from the latest backup",
        CheckDepth.RestoreUnspecified => "Restore check · how many files was not recorded",
        _ => "Repository check · depth was not recorded",
    };

    /// <summary>The recorded results that answer for a check of this kind.
    /// A data sample also checks the structure; an old check of unknown
    /// depth counts as a structure check.</summary>
    internal static bool Answers(CheckKind kind, CheckDepth depth) => kind switch
    {
        CheckKind.Structure => depth is CheckDepth.RepositoryStructure or CheckDepth.SavedDataSample or CheckDepth.AllData or CheckDepth.Unknown,
        CheckKind.DataSample => depth is CheckDepth.SavedDataSample or CheckDepth.AllData,
        CheckKind.FullDataRead => depth is CheckDepth.AllData,
        _ => depth is CheckDepth.RestoreSample or CheckDepth.RestoreAllFiles or CheckDepth.RestoreUnspecified,
    };

    /// <summary>The backup's destinations, by <see cref="Backup.TargetKey"/>.</summary>
    internal static IReadOnlyList<string> Places(Backup backup)
        => backup.Targets.Select(t => Backup.TargetKey(t.DestinationId, t.StorageName)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>What each destination's part found, or null when a part
    /// doesn't name its destination.</summary>
    private static IReadOnlyDictionary<string, BackupRunStatus>? AtEach(IReadOnlyList<BackupCheckResult> checks)
    {
        var at = new Dictionary<string, BackupRunStatus>(StringComparer.OrdinalIgnoreCase);
        foreach (var check in checks)
        {
            var slash = check.TargetKey.IndexOf('/');
            if (slash <= 0) return null;
            var key = Backup.TargetKey(check.TargetKey[..slash], check.TargetKey[(slash + 1)..]);
            if (!at.TryGetValue(key, out var known) || known != BackupRunStatus.Failed) at[key] = check.Status;
        }
        return at;
    }

    /// <summary>The failed check <paramref name="failed"/> passed since, by a
    /// check <paramref name="answers"/> accepts, at every destination it failed
    /// at. A check of the USB drive alone, back after the week-end, turned a
    /// backup green whose other storage was still damaged (review, 29 December
    /// 2026, U463).</summary>
    private static bool PassedSince(Backup backup, IReadOnlyList<BackupCheckEntry> entries, BackupCheckEntry failed, Func<CheckDepth, bool> answers)
    {
        var places = failed.FailedAt(backup);
        return places.Count == 0
            ? entries.Any(x => x.Status == BackupRunStatus.Success && x.When > failed.When && answers(x.Depth))
            : places.All(p => entries.Any(x => x.When > failed.When && x.StatusAt(p) == BackupRunStatus.Success && answers(x.Depth)));
    }

    private static CheckDepth DepthOf(CheckKind kind) => kind switch
    {
        CheckKind.Structure => CheckDepth.RepositoryStructure,
        CheckKind.DataSample => CheckDepth.SavedDataSample,
        CheckKind.FullDataRead => CheckDepth.AllData,
        _ => CheckDepth.RestoreSample,
    };

    /// <summary>What a check entry checks: a restore check of every file is
    /// "all files", whatever its kind alone says (U413).</summary>
    internal static CheckDepth DepthOf(BackupCheck check)
        => check.Kind == CheckKind.TestRestore && check.RestoreOptions().EveryFile ? CheckDepth.RestoreAllFiles : DepthOf(check.Kind);

    private static CheckDepth DepthOf(CheckKind kind, TestRestoreOptions? options)
        => kind == CheckKind.TestRestore && options is { } o ? (o.EveryFile ? CheckDepth.RestoreAllFiles : CheckDepth.RestoreSample) : DepthOf(kind);

    public static List<BackupCheckEntry> Entries(Backup backup, IEnumerable<RunRecord> history)
    {
        var runs = history as IReadOnlyCollection<RunRecord> ?? history.ToList();
        history = runs;
        var entries = new List<BackupCheckEntry>();
        // A check you stopped is not a result (U242).
        // Checks of storage since erased say nothing about what is stored now.
        foreach (var run in RestorableRuns.SinceErase(backup, history).Where(r => r.BackupId == backup.Id && r.EndedUtc is not null && RunLifecycle.StateOf(r) != RunState.StoppedByYou))
        {
            // A check that could not reach its destination (no network, a
            // name that did not resolve) found nothing about the backup: no
            // result, as for a drive not plugged in (U287, owner 30 November
            // 2026: local_c and local_d red after waking without a network).
            if (Unreachable(run)) continue;
            // Nor is the part of one whose connection went away while it ran:
            // it waits, and the tile was red with a check that said so (U463).
            var results = run.Checks.Where(c => !(c.Status == BackupRunStatus.Failed && run.Cells.Any(cell => Waits(cell)
                && cell.DestinationName == c.DestinationName && Backup.TargetKey("", cell.StorageName) == Backup.TargetKey("", c.TargetKey[(c.TargetKey.IndexOf('/') + 1)..])))).ToList();
            if (results.Count == 0 && run.Cells.Count > 0 && run.Kind == RunKind.Check && run.Cells.All(Waits)) continue;
            // The same once its details have expired ("Keep logs for"): the copy left
            // names no part, and a check that had waited for its drive read as
            // incomplete within the quiet period (U465).
            if (results.Count == 0 && run.Cells.Count == 0 && run.Kind == RunKind.Check && run.Status == BackupRunStatus.Skipped) continue;
            if (results.Count > 0)
            {
                foreach (var group in results.GroupBy(c => c.Depth))
                {
                    var checks = group.ToList();
                    var status = checks.Any(c => c.Status == BackupRunStatus.Failed) ? BackupRunStatus.Failed
                        : checks.All(c => c.Status == BackupRunStatus.Success) ? BackupRunStatus.Success : BackupRunStatus.Warning;
                    if (run.Kind == RunKind.Check && run.Status != BackupRunStatus.Success
                        && checks.Select(c => c.TargetKey).Distinct().Count() < backup.Targets.Select(t => t.DestinationId + "/" + t.StorageName).Distinct().Count())
                        status = run.Status;
                    if (run.Kind == RunKind.Backup)
                    {
                        var observed = checks.Select(c => c.TargetKey).ToHashSet(StringComparer.Ordinal);
                        if (backup.Targets.Any(t => !observed.Contains(t.DestinationId + "/" + t.StorageName)) && status == BackupRunStatus.Success)
                            status = BackupRunStatus.Warning;
                    }
                    var detail = string.Join("\n", checks.Select(c => string.IsNullOrEmpty(c.DestinationName) ? c.Summary : c.DestinationName + ": " + c.Summary));
                    if (status == BackupRunStatus.Warning) detail += "\nThis check did not establish success for every configured destination.";
                    entries.Add(new(run.Id, checks.Max(c => c.EndedUtc), status, group.Key, detail,
                        run.Kind is RunKind.Check or RunKind.TestRestore ? TookOf(run) : null) { Options = run.RestoreOptions, At = AtEach(checks) });
                }
            }
            // A sample test restore entry (U179): its test restore saved its
            // own record with the result. Only a run that could not start the
            // test restore stands for it here.
            else if (run.Kind == RunKind.Check && run.CheckKind is { } kind)
            {
                if (kind == CheckKind.TestRestore && run.Cells.Any(c => !c.DestinationUnavailable && c.Status is BackupRunStatus.Success)) continue;
                // A restore check that ran saved its own record, with how many
                // files it checked: that record is its result. This one,
                // counted too and taken for a sample, made Retry run the
                // backup's 1% check after an all-files check failed (U413).
                if (kind == CheckKind.TestRestore && RestoreRecordWithin(history, run)) continue;
                entries.Add(new(run.Id, run.EndedUtc!.Value, run.Status, DepthOf(kind, run.RestoreOptions), run.Summary, TookOf(run)) { Options = run.RestoreOptions });
            }
            else if (run.Kind is RunKind.Check or RunKind.TestRestore)
            {
                // Old restore records did not preserve sample/full scope. A
                // worker that stopped before it could report says nothing
                // about the backup: the check did not finish (U282).
                entries.Add(new(run.Id, run.EndedUtc!.Value, RunLifecycle.StateOf(run) == RunState.Interrupted && run.Status == BackupRunStatus.Failed ? BackupRunStatus.Warning : run.Status,
                    run.Kind == RunKind.TestRestore ? CheckDepth.RestoreUnspecified : CheckDepth.Unknown,
                    run.Summary + (run.Kind == RunKind.TestRestore ? "\nHistorical record: the sample/full setting was not saved." : ""), TookOf(run)));
            }
        }
        if (backup.LastVerifyUtc is { } when && backup.LastVerifyPass is { } passed
            // A restore check that could not reach its destination is no result (U287).
            && !(!passed && EngineErrorClassifier.Classify(backup.LastVerifySummary) == EngineErrorClassifier.Verdict.Tolerable)
            && !entries.Any(e => e.Depth is CheckDepth.RestoreSample or CheckDepth.RestoreAllFiles or CheckDepth.RestoreUnspecified && Math.Abs((e.When - when).TotalSeconds) < 2))
            entries.Add(new("", when, passed ? BackupRunStatus.Success : BackupRunStatus.Failed,
                backup.LastVerifyWasSample ? CheckDepth.RestoreSample : CheckDepth.RestoreAllFiles,
                backup.LastVerifySummary ?? "Saved restore check result; its detailed log is no longer available."));
        return entries.OrderByDescending(e => e.When).ToList();
    }

    private static string Ago(DateTime nowUtc, DateTime when) => HumanFormat.Ago(when, nowUtc);

    /// <summary>Whether the restore check this check run started saved its
    /// own record: one of the backup's, started while the run went.</summary>
    private static bool RestoreRecordWithin(IEnumerable<RunRecord> history, RunRecord check)
        => history.Any(r => r.Kind == RunKind.TestRestore && r.BackupId == check.BackupId && r.Checks.Count > 0
            && r.StartedUtc >= check.StartedUtc.AddSeconds(-5) && r.StartedUtc <= (check.EndedUtc ?? DateTime.MaxValue));

    /// <summary>A part of a check that waits for its destination.</summary>
    private static bool Waits(CellOutcome cell) => cell.DestinationUnavailable || cell is { Status: BackupRunStatus.Skipped, WaitingFor: not null };

    /// <summary>A check or restore check that failed only because its
    /// destination could not be reached (U287): nothing was checked.</summary>
    internal static bool Unreachable(RunRecord run)
        => run.Kind is RunKind.Check or RunKind.TestRestore && run.Status == BackupRunStatus.Failed
        && !run.Cells.Any(c => c.Status is BackupRunStatus.Success or BackupRunStatus.Warning)
        && !run.Checks.Any(c => c.Status is BackupRunStatus.Success or BackupRunStatus.Warning)
        && EngineErrorClassifier.Classify(run.Summary + "\n" + string.Join("\n", run.Errors)) == EngineErrorClassifier.Verdict.Tolerable;

    /// <summary>The time the check worked, its wait for its turn left out.</summary>
    private static TimeSpan? TookOf(RunRecord run)
        => run.EndedUtc is { } ended && run.StartedUtc > DateTime.MinValue && run.WorkingTime(ended) is { } worked && worked > TimeSpan.Zero
            ? worked : null;

    /// <summary>When this check was last due and has not run since, or null:
    /// a scheduled check past its next time after its latest result, or one
    /// after each backup older than the latest backup.</summary>
    private static bool Overdue(Backup backup, BackupCheck check, BackupCheckEntry? latest, DateTime nowUtc)
    {
        // A backup with automatic backups off runs no scheduled checks either.
        if (check.Schedule is { } schedule)
            // A time the schedule passes over after a recent pass (U268) is
            // not overdue: a check run on Thursday was called overdue on Sunday,
            // when its Sunday run was passed over on purpose (U436).
            return backup.Enabled && schedule.NextDueUtc(latest?.When ?? backup.CreatedUtc,
                latest is { Status: BackupRunStatus.Success } ? latest.When : null) is { } due && nowUtc > due;
        return backup.LastRunStartUtc is { } lastBackup && (latest is null || latest.When < lastBackup)
            && backup.LastRunStatus is BackupRunStatus.Success or BackupRunStatus.Warning;
    }

    /// <summary>This check's latest result in a few words ("passed 2 d ago",
    /// "not run yet"), for the Verify window (U213).</summary>
    public static string LatestOf(Backup backup, BackupCheck check, IReadOnlyList<BackupCheckEntry> entries, DateTime nowUtc)
    {
        var latest = entries.FirstOrDefault(e => Answers(check.Kind, e.Depth));
        if (latest is null) return "not run yet";
        var result = latest.Status switch
        {
            BackupRunStatus.Success => "passed",
            BackupRunStatus.Failed => "failed",
            BackupRunStatus.Warning => "incomplete",
            _ => "not done",
        };
        return $"{result} {Ago(nowUtc, latest.When)}";
    }

    /// <summary>One line per check of the backup: its latest result (U179).</summary>
    public static IReadOnlyList<string> KindLines(Backup backup, IReadOnlyList<BackupCheckEntry> entries, DateTime nowUtc)
        => KindLinePairs(backup, entries, nowUtc).Select(p => p.Line).Distinct().ToList();

    /// <summary>The checks the hover's first lines do not already name, by
    /// their latest result (U282, owner 28 November 2026: "Latest result of
    /// other checks instead of each check, so we don't include redundant
    /// info").</summary>
    private static IReadOnlyList<string> OtherLines(Backup backup, IReadOnlyList<BackupCheckEntry> entries, DateTime nowUtc, Func<CheckKind, bool> shown)
        => KindLinePairs(backup, entries, nowUtc).Where(p => !shown(p.Kind)).Select(p => p.Line).Distinct().ToList();

    private static IEnumerable<(CheckKind Kind, string Line)> KindLinePairs(Backup backup, IReadOnlyList<BackupCheckEntry> entries, DateTime nowUtc)
        => BackupCheck.InRunOrder(backup.Checks).Select(check => (check.Kind, KindLine(backup, check, entries, nowUtc)));

    private static string KindLine(Backup backup, BackupCheck check, IReadOnlyList<BackupCheckEntry> entries, DateTime nowUtc)
        {
            var latest = entries.FirstOrDefault(e => Answers(check.Kind, e.Depth));
            var name = BackupCheck.Name(check.Kind);
            if (latest is null) return $"{name} · not run yet";
            var result = latest.Status switch
            {
                BackupRunStatus.Success => "passed",
                BackupRunStatus.Failed => "failed",
                BackupRunStatus.Warning => "incomplete",
                _ => "not done",
            };
            // ", due now" rather than a third " · " part: hovers put each part
            // after the second on its own line (U265).
            // How long it took, on hover only (owner, 28 November 2026: "the
            // duration of each last check is missing on hover").
            return $"{name} · {result} {Ago(nowUtc, latest.When)}"
                + (latest.Took is { } took ? ", took " + HumanFormat.Duration(took) : "")
                + (Overdue(backup, check, latest, nowUtc) ? ", due now" : "");
        }

    /// <param name="nothingStored">No run of this backup has stored anything
    /// yet: there is nothing to check (U200).</param>
    /// <param name="quietSkip">The card shows the backup's last run as a
    /// quiet skip (U269), whatever the saved settings say yet.</param>
    /// <param name="firstBackupUtc">When the backup's first successful backup
    /// ended (U283); the backup's creation when not known.</param>
    public static BackupCheckState State(Backup backup, IReadOnlyList<BackupCheckEntry> entries, DateTime nowUtc, bool nothingStored = false,
        bool quietSkip = false, DateTime? firstBackupUtc = null, bool firstBackupDone = true)
    {
        var kinds = KindLines(backup, entries, nowUtc);
        // The text, then the checks it does not name (U282).
        string Others(string text, Func<CheckKind, bool> shown) => Hover(text, OtherLines(backup, entries, nowUtc, shown), "Latest result of other checks");
        // Nothing backed up yet: a check found nothing to check, whatever it
        // recorded (U257, owner 16 November 2026: "It shouldn't even have run
        // a backup health (stayed neutral until first backup completed)").
        if (nothingStored && backup.Checks.Count > 0)
            return new("No checks yet: nothing backed up so far", "never", "",
                Hover("This backup has not stored anything yet, so there is nothing to check. Its checks start after its first backup that succeeds.", kinds)) { Kinds = kinds };
        if (entries.Count == 0 && backup.Checks.Count == 0)
            return new("No checks set up", "never", "", "Add checks in this backup's settings, under Checks.") { Kinds = kinds, Standing = CheckStanding.None };
        var latest = entries.Count > 0 ? entries[0] : null;
        // A failure stays until a later check that passes covers at least as
        // much (U282): the same check, or a deeper one of its family. A data
        // check reads the structure too; a shallower success never clears a
        // deeper failure, and a data check never clears a restore check.
        // Every check the backup runs on its schedule passing since then clears
        // it too (U381, owner 11 December 2026: a failed manual check should
        // show "until all scheduled checks pass (only these can override it,
        // this is what the user is supposed to trust to be good enough for his
        // purpose)"), so one deeper check tried once is not red forever.
        // At each destination that failed: another's pass says nothing of it (U463).
        bool ScheduledPassedSince(BackupCheckEntry e) => backup.Checks.Count > 0
            && backup.Checks.All(c => PassedSince(backup, entries, e, d => Answers(c.Kind, d)));
        var unresolved = entries.FirstOrDefault(e => e.Status == BackupRunStatus.Failed
            && !PassedSince(backup, entries, e, d => Clears(d, e.Depth))
            && !ScheduledPassedSince(e));
        // The newest failure set aside that way, named in the hover of a green tile.
        var setAside = entries.FirstOrDefault(e => e.Status == BackupRunStatus.Failed && !PassedSince(backup, entries, e, d => Clears(d, e.Depth)));
        var ago = latest is null ? "" : Ago(nowUtc, latest.When);
        // The hover (U282, owner 28 November 2026: "The hover on Backup health
        // is also not very clear, maybe even inconsistent"): what the tile
        // says first, in the same words, then why, then the other checks'
        // latest results (Retry and View logs are on the tile itself).
        if (unresolved is not null)
            return new($"{DepthName(unresolved.Depth)} failed · {Ago(nowUtc, unresolved.When)}", "fail", unresolved.Scope,
                Others(Explain(unresolved, "failed", nowUtc), k => Answers(k, unresolved.Depth))) { Kinds = kinds, Failed = unresolved, Standing = CheckStanding.Failed, StandingUtc = unresolved.When };
        if (latest is not null && latest.Status != BackupRunStatus.Success)
            return new($"{DepthName(latest.Depth)} incomplete · {ago}", "stale", latest.Scope,
                Others(Explain(latest, "did not finish", nowUtc), k => Answers(k, latest.Depth))) { Kinds = kinds, Standing = CheckStanding.Incomplete, StandingUtc = latest.When };
        // Green only once every check has passed at least once (U283, owner
        // 28 November 2026: "the user knows that green means it has been fully
        // checked at least once"). Each runs right after the first backup
        // (CheckTiming.FollowUp): neutral meanwhile, orange a day after the
        // first backup, calm while the backup's drive is away.
        var pending = BackupCheck.InRunOrder(backup.Checks)
            .Where(c => !entries.Any(e => Answers(c.Kind, e.Depth) && e.Status == BackupRunStatus.Success)).ToList();
        if (pending.Count > 0)
        {
            var ran = pending.Any(c => entries.Any(e => Answers(c.Kind, e.Depth)));
            var label = pending.Count == 1
                ? $"{BackupCheck.Name(pending[0].Kind)} not {(ran ? "passed" : "run")} yet"
                : $"{pending.Count} checks not {(ran ? "passed" : "run")} yet";
            var due = (firstBackupUtc ?? backup.CreatedUtc) + FirstChecksDue;
            // Not before the first backup has run to its end: the checks
            // wait for it (U344: a first backup cut short by an update).
            var late = firstBackupDone && nowUtc >= due && backup.Enabled && !quietSkip && !backup.IsQuietSkip(backup.LastRunStatus, false, nowUtc);
            var why = "Each check runs once right after the first backup; the tile turns green once every check has passed."
                + (late ? $" {(pending.Count == 1 ? "This one was" : "These were")} due within a day of the first backup." : "");
            return new(label, late ? "stale" : "never", "",
                Others(label + ".\n" + why + (latest is null ? "" : "\n\nLatest check: " + Explain(latest, "passed", nowUtc)),
                    k => pending.Count == 1 && k == pending[0].Kind || latest is not null && Answers(k, latest.Depth)))
            { Kinds = kinds, Pending = true };
        }
        if (latest is null)
            return new("No checks recorded", "never", "", Hover("The first check will appear here.", kinds)) { Kinds = kinds };
        {
            var overdue = BackupCheck.InRunOrder(backup.Checks)
                .FirstOrDefault(c => Overdue(backup, c, entries.FirstOrDefault(e => Answers(c.Kind, e.Depth)), nowUtc));
            // Its backup skipped quietly (drive not plugged in, U269): a check
            // falling due meanwhile is not flagged either until the quiet period ends.
            if (overdue is not null && !quietSkip && !backup.IsQuietSkip(backup.LastRunStatus, false, nowUtc))
                return new($"{BackupCheck.Name(overdue.Kind)} overdue · {ago}", "stale", latest.Scope,
                    Others($"The {BackupCheck.Name(overdue.Kind).ToLowerInvariant()} is due: another kind of check does not replace it.\n\nLatest check: "
                        + Explain(latest, "passed", nowUtc), k => k == overdue.Kind || Answers(k, latest.Depth))) { Kinds = kinds, Standing = CheckStanding.Overdue };
        }
        var passedText = Explain(latest, "passed", nowUtc);
        if (setAside is not null)
            passedText += $"\n\nEarlier, the {DepthName(setAside.Depth).ToLowerInvariant()} failed {Ago(nowUtc, setAside.When)}. "
                + "Every check this backup runs on its schedule has passed since, so the backup counts as healthy. Run that check again to see whether it now passes.";
        return new($"{DepthName(latest.Depth)} passed · {ago}", "ok", latest.Scope, Others(passedText, k => Answers(k, latest.Depth))) { Kinds = kinds, Standing = CheckStanding.Passed, StandingUtc = latest.When };
    }

    /// <summary>Whether a check that passed clears an earlier failure (U282):
    /// same family, at least as deep. Structure (or an old check of unknown
    /// depth), then a data sample, then all data; a restore sample, then all
    /// files.</summary>
    internal static bool Clears(CheckDepth passed, CheckDepth failed)
    {
        static (int Family, int Level) Rank(CheckDepth d) => d switch
        {
            CheckDepth.RepositoryStructure or CheckDepth.Unknown => (0, 0),
            CheckDepth.SavedDataSample => (0, 1),
            CheckDepth.AllData => (0, 2),
            CheckDepth.RestoreAllFiles => (1, 1),
            _ => (1, 0),
        };
        var (p, f) = (Rank(passed), Rank(failed));
        return p.Family == f.Family && p.Level >= f.Level;
    }

    /// <summary>One result in plain lines: "Restore check (1% of files) failed
    /// 4h ago, took 3m 2s.", then what it found. A summary whose first line
    /// names the check gives that name, with its extent.</summary>
    internal static string Explain(BackupCheckEntry entry, string verdict, DateTime nowUtc)
    {
        var lines = entry.Summary.Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var name = DepthName(entry.Depth);
        if (lines.Count > 0 && lines[0].Length <= 60 && !lines[0].Contains(':')
            && (lines[0].StartsWith("Structure check", StringComparison.Ordinal) || lines[0].StartsWith("Data check", StringComparison.Ordinal)
                || lines[0].StartsWith("Restore check", StringComparison.Ordinal)))
        {
            name = lines[0];
            lines.RemoveAt(0);
        }
        var head = $"{name} {verdict} {Ago(nowUtc, entry.When)}" + (entry.Took is { } took ? ", took " + HumanFormat.Duration(took) : "") + ".";
        return lines.Count == 0 ? head : head + "\n" + string.Join("\n", lines);
    }

    /// <summary>The newest check was stopped by you (U242): the card says so
    /// on a first line with the stop icon ("Restore check stopped by you · 3 min
    /// ago"), and the last completed check on a second line with its own icon
    /// ("Restore check passed · 2 d ago"). Stopping a check says nothing about
    /// the backup's health, so the tile keeps the completed check's colour
    /// (owner, 15 November 2026: "we can still show the cell in green"). A
    /// failing, incomplete or overdue check keeps its warning.</summary>
    public static BackupCheckState WithStopByYou(BackupCheckState state, string backupId, IEnumerable<RunRecord> runs, DateTime? nowUtc = null)
    {
        if (state.Tone is not ("ok" or "never")) return state;
        var newest = runs.Where(r => r.BackupId == backupId && r.EndedUtc is not null && r.Kind is RunKind.Check or RunKind.TestRestore)
            .OrderByDescending(r => r.EndedUtc).FirstOrDefault();
        if (newest is not { StoppedByYou: true }) return state;
        var name = newest.Kind == RunKind.TestRestore || newest.CheckKind == CheckKind.TestRestore ? "Restore check"
            : newest.CheckKind is { } kind ? BackupCheck.Name(kind) : "Check";
        var completed = state.Tone == "ok" ? state.Label : "No check completed yet";
        return state with
        {
            Label = $"{name} stopped by you · {HumanFormat.Ago(newest.EndedUtc!.Value, nowUtc ?? DateTime.UtcNow)}",
            Completed = completed, CompletedTone = state.Tone, StoppedByYou = true,
            Details = newest.Summary + "\n\nLast completed: " + completed + (state.Tone == "ok" ? "\n" + state.Details : ""),
        };
    }

    /// <summary>A recorded check by the name the Checks list uses (U179).</summary>
    internal static string DepthName(CheckDepth depth) => depth switch
    {
        CheckDepth.RepositoryStructure => "Structure check",
        CheckDepth.SavedDataSample => "Data check",
        CheckDepth.AllData => "Data check (all data)",
        CheckDepth.RestoreSample => "Restore check",
        CheckDepth.RestoreAllFiles => "Restore check (all files)",
        CheckDepth.RestoreUnspecified => "Restore check",
        _ => "Check",
    };

    /// <summary>The check a Retry runs for a failed result (U281): the same
    /// check again (U413). A restore check whose choices were kept runs with
    /// those choices (every file, today's originals compared); the backup's
    /// own entry when it is that check. Otherwise the backup's own check that
    /// covers it, the cheapest first, or one run once of the kind recorded.</summary>
    public static BackupCheck RetryFor(Backup backup, BackupCheckEntry failed)
    {
        if (failed.Options is { } options)
        {
            options = options with { Full = options.EveryFile, SamplePercent = options.EveryFile ? 100 : options.SamplePercent,
                MaximumSampleBytes = options.EveryFile ? 0 : options.MaximumSampleBytes };
            var same = backup.Checks.FirstOrDefault(c => c.Kind == CheckKind.TestRestore && Same(c.RestoreOptions(), options));
            return same ?? new BackupCheck { Kind = CheckKind.TestRestore, SamplePercent = options.SamplePercent,
                MaximumBytes = options.MaximumSampleBytes, CompareOriginals = options.CompareOriginals, OnceOptions = options };
        }
        var own = BackupCheck.InRunOrder(backup.Checks).FirstOrDefault(c => Clears(DepthOf(c), failed.Depth));
        if (own is not null) return own;
        return new BackupCheck
        {
            Kind = failed.Depth switch
            {
                CheckDepth.SavedDataSample => CheckKind.DataSample,
                CheckDepth.AllData => CheckKind.FullDataRead,
                CheckDepth.RestoreSample or CheckDepth.RestoreUnspecified or CheckDepth.RestoreAllFiles => CheckKind.TestRestore,
                _ => CheckKind.Structure,
            },
            SamplePercent = failed.Depth == CheckDepth.RestoreAllFiles ? 100 : 1,
            MaximumBytes = failed.Depth == CheckDepth.RestoreAllFiles ? 0 : BackupCheck.OneGiB,
        };
    }

    /// <summary>Two restore checks that check the same: every file of both,
    /// or the same share and limit; and both compare with today's originals or neither.</summary>
    private static bool Same(TestRestoreOptions a, TestRestoreOptions b)
        => a.CompareOriginals == b.CompareOriginals && (a.EveryFile && b.EveryFile
            || !a.EveryFile && !b.EveryFile && a.SamplePercent == b.SamplePercent && a.MaximumSampleBytes == b.MaximumSampleBytes);

    /// <summary>The card's hover: the result, then each check's latest result.</summary>
    internal static string Hover(string text, IReadOnlyList<string> kinds, string title = "Latest result of each check")
        => kinds.Count == 0 ? text : text + "\n\n" + title + ":\n" + string.Join("\n", kinds);
}
