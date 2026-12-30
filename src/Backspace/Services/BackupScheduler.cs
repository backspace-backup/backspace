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

/// <summary>One scheduled entry: a backup, one of its checks (U179), or its
/// cleanup.</summary>
/// <param name="OnlyTargets">A backup's destinations that waited for the
/// network (U226), run on their own once it is back; null for a regular run.</param>
/// <param name="FollowUp">A check run after its backup, beside its schedule,
/// and why (U266: "overdue"); null for a run at its scheduled time.</param>
/// <param name="CleanupCatchUp">The cleanup after a backup, which waited
/// for these destinations (<paramref name="OnlyTargets"/>), run once they can
/// be reached (U414).</param>
/// <param name="AfterNetworkWait">The <paramref name="FollowUp"/> is a check
/// that waited for a network destination, run again after a network change
/// or a day (U416); <paramref name="FollowsUtc"/> is when it waited.</param>
public sealed record SchedulePlan(Backup Backup, ScheduledTaskKind Kind, BackupSchedule Schedule, BackupCheck? Check = null,
    IReadOnlyList<string>? OnlyTargets = null, string? FollowUp = null, DateTime FollowsUtc = default, bool CleanupCatchUp = false,
    bool AfterNetworkWait = false)
{
    internal string Key => Check is null ? Backup.Id + "/" + Kind : Backup.Id + "/" + Kind + "/" + Check.Id;
    /// <summary>What 1.28.5 and older saved for an "every N hours" schedule (U464).</summary>
    internal string? TimingBefore => Schedule.Frequency == ScheduleFrequency.Hourly ? BaseTiming : null;

    private string BaseTiming => FormattableString.Invariant(
        $"{Schedule.Frequency}|{Schedule.TimeOfDay.Ticks}|{Schedule.WeeklyDaysBitmask}|{Schedule.HourlyInterval}");

    internal string Timing => BaseTiming
        // A custom schedule's own fields (U305); other kinds keep the timing
        // they had, so their next time is not recomputed by an update.
        + (Schedule.Frequency == ScheduleFrequency.Custom
            ? FormattableString.Invariant($"|{Schedule.CustomEvery}|{Schedule.CustomUnit}|{Schedule.StartDate?.Date.Ticks ?? 0}")
            // A first backup that stood for today's run (U350) moves the next one.
            // Day and night (U464): the next time is worked out again.
            : Schedule.Frequency == ScheduleFrequency.Hourly ? FormattableString.Invariant($"|day and night {Schedule.HoursCountedFrom}")
            : Schedule.StartDate is { } start
                ? FormattableString.Invariant($"|from {start.Date.Ticks}") : "");

    /// <summary>Checks due at the same time come in run order, cheapest first,
    /// and then run one after another (U179). Backups come in the order of
    /// Backups (U303), so backups due together also start in that order.</summary>
    public static IReadOnlyList<SchedulePlan> From(AppConfig config)
    {
        var plans = new List<SchedulePlan>();
        foreach (var backup in BackupOrder.Of(config))
        {
            plans.Add(new(backup, ScheduledTaskKind.Backup, backup.Schedule));
            foreach (var check in BackupCheck.InRunOrder(backup.Checks).Where(c => c.Schedule is not null))
                plans.Add(new(backup, ScheduledTaskKind.Check, check.Schedule!, check));
            if (backup.PruneSchedule is not null) plans.Add(new(backup, ScheduledTaskKind.Prune, backup.PruneSchedule));
        }
        return plans;
    }
}

/// <summary>When each plan is next due. Saved beside the settings, so a run
/// missed while the computer was off or Backspace was closed happens once
/// afterwards, as Task Scheduler's "start when available" did.</summary>
internal sealed class ScheduleState
{
    /// <param name="RunningSlotUtc">Set while a backup runs, until it ends.
    /// Still set when the schedule starts again means the run was cut short
    /// (a crash, a power loss, a restart, Windows shutting down or Quit), and
    /// it is resumed (U131).</param>
    /// <param name="ResumeDue">NextUtc is such a resume, due at once.</param>
    /// <param name="Resuming">The resume is running. A resume cut short is
    /// not resumed again: the next scheduled time is the next try, so a run
    /// that keeps failing in the same way doesn't start at every launch.</param>
    /// <param name="Pending">A backup's network destinations left waiting by
    /// its last run (U226), as <see cref="Backup.TargetKey"/>s. They run on
    /// their own once the network allows, beside the regular schedule.</param>
    /// <param name="PendingNeedsChange">They couldn't be reached although the
    /// network seemed fine: they run again after a network change, or a day
    /// later, never in a loop.</param>
    /// <param name="CleanupPending">Destinations whose cleanup after a backup
    /// could not reach them and waits (U414), as <see cref="Backup.TargetKey"/>s.
    /// It runs after a network change, or a day after it was last tried,
    /// unless the next backup runs it first.</param>
    /// <param name="CleanupTriedUtc">When it was last tried.</param>
    internal sealed record Entry(DateTime NextUtc, string Timing, DateTime? RunningSlotUtc = null,
        bool ResumeDue = false, bool Resuming = false, string[]? Pending = null, DateTime? PendingSinceUtc = null,
        bool PendingNeedsChange = false, string[]? CleanupPending = null, DateTime? CleanupTriedUtc = null);

    internal static string BackupKey(string backupId) => backupId + "/" + ScheduledTaskKind.Backup;

    /// <summary>Records that a backup was cut short while it ran, so that it
    /// is resumed when the schedule next starts. Also used for backups the
    /// service started outside the schedule (Backspace --run). False when it
    /// can't be: the backup has no schedule, or a resume crashed or lost power
    /// (so a backup that brings the computer down doesn't restart forever).</summary>
    /// <param name="stopped">Backspace stopped it cleanly (Windows shutting
    /// down or restarting, an update, Quit): it resumes again, even if it was
    /// already a resume.</param>
    internal static bool MarkCutShort(string path, string backupId, bool stopped = false)
    {
        var state = Load(path);
        if (state.Entries.GetValueOrDefault(BackupKey(backupId)) is not { } entry
            || ScheduleSlots.CutShort(entry, stopped) is not { } cut) return false;
        state.Set(BackupKey(backupId), cut);
        state.Save();
        return true;
    }
    private readonly string _path;
    internal Dictionary<string, Entry> Entries { get; } = new(StringComparer.Ordinal);
    internal bool Changed { get; private set; }

    private ScheduleState(string path) => _path = path;

    internal static ScheduleState Load(string path)
    {
        var state = new ScheduleState(path);
        try
        {
            if (!File.Exists(path)) return state;
            // A file another program holds (Dropbox, a virus scanner) is
            // waited for, never taken as empty: that lost the times and the
            // backups cut short, and skipped due runs (U135, 4 November 2026).
            var bytes = FileAccessRetry.Get(() => File.ReadAllBytes(path), path);
            var saved = JsonSerializer.Deserialize<Dictionary<string, Entry>>(bytes);
            if (saved is not null) foreach (var (key, entry) in saved) state.Entries[key] = entry;
        }
        catch (Exception ex) when (ex is JsonException || ex is IOException or UnauthorizedAccessException && !FileAccessRetry.IsLock(ex))
        {
            // Starting again from the next due times loses at most one catch-up run.
            AppLogger.For<ScheduleState>().Warning(ex, "The saved schedule times could not be read; using the next scheduled times");
            state.Changed = true;
        }
        return state;
    }

    internal void Set(string key, Entry? entry)
    {
        if (entry is null ? Entries.Remove(key) : !Equals(Entries.GetValueOrDefault(key), entry))
        {
            if (entry is not null) Entries[key] = entry;
            Changed = true;
        }
    }

    internal void Save()
    {
        if (!Changed) return;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var staging = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(staging, JsonSerializer.SerializeToUtf8Bytes(Entries));
            FileAccessRetry.Run(() => File.Move(staging, _path, overwrite: true), _path);
            Changed = false;
        }
        finally { try { if (File.Exists(staging)) File.Delete(staging); } catch { /* Preserve the original error. */ } }
    }
}

/// <summary>When a scheduled check also runs after its backup, and when its
/// scheduled time is passed over (owner, 27 November 2026, "OK for 1-4").</summary>
internal static class CheckTiming
{
    /// <summary>U266 ("If after running a backup, a check is overdue, it'd
    /// make sense to queue it after the backup so it isn't delayed further"):
    /// a check whose last run was interrupted (stopped, skipped, cut short),
    /// failed, or is overdue runs once after its backup's next successful run,
    /// instead of waiting for its next scheduled time. Once per backup: a try
    /// after that backup, whatever its result, waits for the next one. The
    /// reason, and the backup it follows, or null.
    /// <para>A check that has never run runs after the first backup (U283,
    /// owner 28 November 2026: "always make all the scheduled checks after
    /// the first successful backup"). One stopped by the longest run
    /// (<paramref name="longestRun"/>, Settings) waits for its next
    /// scheduled time instead, so it is never cut again and again.</para></summary>
    /// <param name="Only">The destinations it is wanted at, by <see cref="Backup.TargetKey"/>; null for all.</param>
    internal sealed record Follow(string Why, DateTime BackupUtc, IReadOnlyList<string>? Only = null);

    internal static Follow? FollowUp(Backup backup, BackupCheck check, IReadOnlyList<RunRecord> history, DateTime nowUtc,
        TimeSpan? longestRun = null)
    {
        if (check.Schedule is not { } schedule) return null;
        // Only a backup that ran to its end: one stopped for an update after
        // its first source made a data check start in the middle of a first
        // backup (U321, owner 5 December 2026).
        var backedUp = history.Where(r => r.BackupId == backup.Id && r.Complete).MaxBy(r => r.EndedUtc);
        if (backedUp?.EndedUtc is not { } after) return null;
        var entries = BackupCheckHistory.Entries(backup, history).Where(e => BackupCheckHistory.Answers(check.Kind, e.Depth)).ToList();
        var latest = entries.FirstOrDefault();
        var attempt = history.Where(r => r.BackupId == backup.Id && r.Kind == RunKind.Check && r.EndedUtc is not null
                && (r.CheckId == check.Id || r.CheckId is null && r.CheckKind == check.Kind))
            .OrderByDescending(r => r.EndedUtc).FirstOrDefault();
        if (latest?.When >= after || attempt?.EndedUtc >= after) return null;
        if (longestRun is { } cap && attempt is { EndedUtc: { } ended } && attempt.Status != BackupRunStatus.Success
            && ended - attempt.StartedUtc >= cap - TimeSpan.FromMinutes(1)) return null;
        if (latest is null && attempt is null) return new("it has not run yet", after);
        // Each destination this backup reached on its own (U463): one found
        // well is not checked again because another was away, up to 1 GiB
        // read again from a cloud at every check while a USB drive was not
        // plugged in.
        var state = attempt is null ? RunState.Succeeded : RunLifecycle.StateOf(attempt);
        var reached = ReachedBy(backup, backedUp).ToList();
        if (reached.Count > 0 && state is RunState.Succeeded or RunState.Warned or RunState.Waited
            && reached.All(p => WaitedAt(attempt, p) || entries.Any(e => e.At is not null && e.StatusAt(p) is not null)))
        {
            var wanted = reached.Select(p => (Place: p, Why: WaitedAt(attempt, p) ? "its last run did not finish" : WhyAt(entries, schedule, p, nowUtc))).Where(w => w.Why is not null).ToList();
            return wanted.Count == 0 ? null : new(wanted[0].Why!, after, wanted.Select(w => w.Place).ToList());
        }
        if (state is RunState.StoppedByYou or RunState.Waited or RunState.Interrupted) return new("its last run did not finish", after);
        if (attempt?.Status == BackupRunStatus.Failed || latest is { Status: not BackupRunStatus.Success }) return new("its last run did not pass", after);
        // A time passed over after a recent pass (U268) doesn't make it overdue (U436).
        if (schedule.NextDueUtc(latest?.When ?? backup.CreatedUtc, latest?.When) is { } due && nowUtc > due)
            return new("it is overdue", after);
        return null;
    }

    /// <summary>The check's last run waited for this destination.</summary>
    private static bool WaitedAt(RunRecord? attempt, string place)
        => attempt?.Cells.Any(c => c.WaitingFor is not null && c.DestinationId is { Length: > 0 } id
            && string.Equals(Backup.TargetKey(id, c.StorageName), place, StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>The destinations a complete backup reached, those it names.</summary>
    private static IEnumerable<string> ReachedBy(Backup backup, RunRecord run)
    {
        var parts = run.Cells.Where(c => c.DestinationId is { Length: > 0 }).GroupBy(c => Backup.TargetKey(c.DestinationId!, c.StorageName), StringComparer.OrdinalIgnoreCase);
        var reached = parts.Where(g => g.All(c => c.Status is BackupRunStatus.Success or BackupRunStatus.Warning)).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return BackupCheckHistory.Places(backup).Where(reached.Contains);
    }

    /// <summary>Why the check is wanted again at one destination: its latest
    /// result there is no pass, or a scheduled time went by since. Null when it
    /// is well there, or was never checked there (its next scheduled run does).</summary>
    private static string? WhyAt(IReadOnlyList<BackupCheckEntry> entries, BackupSchedule schedule, string place, DateTime nowUtc)
        => entries.FirstOrDefault(e => e.StatusAt(place) is not null) is not { } latest ? null
            : latest.StatusAt(place) != BackupRunStatus.Success ? "its last run did not pass"
            : schedule.NextDueUtc(latest.When, latest.When) is { } due && nowUtc > due ? "it is overdue" : null;

    /// <summary>The check is wanted again at <paramref name="target"/>, beside
    /// the destination it waited for: that one's check alone left a storage
    /// found damaged unchecked until the next backup (U463).</summary>
    internal static bool WantedAt(Backup backup, BackupCheck check, IReadOnlyList<RunRecord> history, BackupTarget target, DateTime nowUtc)
        => check.Schedule is { } schedule && WhyAt(BackupCheckHistory.Entries(backup, history).Where(e => BackupCheckHistory.Answers(check.Kind, e.Depth)).ToList(),
            schedule, Backup.TargetKey(target.DestinationId, target.StorageName), nowUtc) is not null;

    /// <summary>U416 (owner, 18 December 2026: "isn't this the exact same kind
    /// of issue [as U414] ... with the same logic?"): a check whose last run
    /// waited for a network destination (no connection, a metered one, or it
    /// could not be reached) runs again after a network change or a day later,
    /// as a waiting cleanup does (U414), besides after the next backup there
    /// (<see cref="FollowUp"/>). Once per waiting run: a try that waits again
    /// waits for the next change. A run that checked a local disk while the
    /// cloud waited counts too, for the cloud alone (review, 29 December 2026,
    /// U463). The reason, the run it follows and the destinations that waited, or null.</summary>
    internal static (string Why, DateTime WaitedUtc, IReadOnlyList<string>? Only)? AfterNetworkWait(Backup backup, BackupCheck check, IReadOnlyList<RunRecord> history,
        DateTime nowUtc, DateTime networkChangedUtc)
    {
        if (check.Schedule is null) return null;
        var attempt = history.Where(r => r.BackupId == backup.Id && r.Kind == RunKind.Check && r.EndedUtc is not null
                && (r.CheckId == check.Id || r.CheckId is null && r.CheckKind == check.Kind))
            .OrderByDescending(r => r.EndedUtc).FirstOrDefault();
        if (attempt is not { EndedUtc: { } waited } || RunLifecycle.StateOf(attempt) is not (RunState.Waited or RunState.Warned or RunState.Failed)) return null;
        var waits = attempt.Cells.Where(c => c.WaitingFor is not null).ToList();
        if (waits.Count == 0) return null;
        var only = waits.All(c => c.DestinationId is { Length: > 0 }) ? waits.Select(c => Backup.TargetKey(c.DestinationId!, c.StorageName)).Distinct().ToList() : null;
        // Taken out of the backup since: nothing waits.
        if (only is not null && !BackupCheckHistory.Places(backup).Any(p => only.Contains(p, StringComparer.OrdinalIgnoreCase))) return null;
        if (networkChangedUtc > waited) return ("the network changed since it waited", waited, only);
        if (nowUtc - waited >= SchedulePlanner.PendingLongestWait) return ("it waited a day for its destination", waited, only);
        return null;
    }

    /// <summary>U268 ("if I run a manual check, a scheduled check within X
    /// time should be ignored"): the scheduled time <paramref name="dueUtc"/>
    /// is passed over when the same check (or a deeper one) passed less than
    /// half its period before it: 3½ days for a weekly check. When it
    /// passed, or null. A check stopped, skipped or failed does not count, and
    /// a pass counts for the destinations it checked: the oldest decides (the
    /// USB drive's check on Friday, after a Sunday without it, left the other
    /// destination unchecked that Sunday, review, 29 December 2026, U463).</summary>
    internal static DateTime? PassedRecently(Backup backup, BackupCheck check, IReadOnlyList<RunRecord> history, DateTime dueUtc)
    {
        if (check.Schedule is not { } schedule) return null;
        var entries = BackupCheckHistory.Entries(backup, history).Where(e => BackupCheckHistory.Answers(check.Kind, e.Depth)).ToList();
        var places = BackupCheckHistory.Places(backup);
        var passed = places.Count == 0 ? entries.FirstOrDefault(e => e.Status == BackupRunStatus.Success)?.When
            : places.Select(p => entries.FirstOrDefault(e => e.StatusAt(p) == BackupRunStatus.Success)?.When ?? DateTime.MinValue).Min();
        return passed is { } at && at > DateTime.MinValue && schedule.PassedOver(dueUtc, at) ? at : null;
    }
}

/// <summary>U400 (owner, 13 December 2026: "like 1h later at the scheduled
/// time they ran again. It should follow the same logic as you implemented to
/// avoid schedule runs to run too quickly after the first initial run"): a
/// scheduled backup is passed over when the same backup ran to its end having
/// started less than half its period before (12 hours for a daily backup), as
/// a scheduled check is after a recent pass (U268). A catch-up, a run you
/// started, or a resumed one counts.</summary>
internal static class BackupTiming
{
    /// <summary>A run dated later than now: the computer's clock was ahead
    /// when it was made (an hour is let go: a small correction).</summary>
    internal static bool InTheFuture(RunRecord run, DateTime nowUtc) => run.StartedUtc - nowUtc > TimeSpan.FromHours(1);

    /// <summary>When the recent complete backup started, or null.</summary>
    internal static DateTime? RanRecently(Backup backup, BackupSchedule schedule, IReadOnlyList<RunRecord> history, DateTime dueUtc)
    {
        return LastComplete(backup, history) is { } started && schedule.PassedOver(dueUtc, started) ? started : null;
    }

    /// <summary>Since when every source is at every destination of the backup:
    /// the start of the oldest of their latest backups by a complete run, or
    /// null when one has none. A run for the cloud alone, after a night
    /// offline, one without the drive that was unplugged, or one made before a
    /// source or destination was added, stood for the whole backup: the
    /// evening's was passed over and the rest went two days without one. A
    /// part a resumed run found done counts from when it was backed up
    /// (review, 29 December 2026, U463). Runs saved before 1.28.6 don't say
    /// which destination a part went to: they count when they reached as many
    /// as the backup has. Those without parts count for all. What was erased
    /// since is no backup, nor is one of the computer this one took over from.</summary>
    internal static DateTime? LastComplete(Backup backup, IEnumerable<RunRecord> history)
    {
        DateTime? everywhere = null;
        var latest = new Dictionary<string, Dictionary<string, DateTime>>(DownloadsRelocation.PathComparer);
        foreach (var source in backup.SourcePaths) latest[source] = new(StringComparer.OrdinalIgnoreCase);
        var destinations = backup.Targets.Select(t => Backup.TargetKey(t.DestinationId, t.StorageName)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var all = history as IReadOnlyCollection<RunRecord> ?? history.ToList();
        var erased = RestorableRuns.ErasedAt(backup, all);
        var tookOver = backup.EarlierComputers.Select(e => e.TakenOverUtc).DefaultIfEmpty(DateTime.MinValue).Max();
        foreach (var run in RestorableRuns.SinceErase(backup, all).Where(r => r.BackupId == backup.Id && r.Complete && r.StartedUtc >= tookOver))
        {
            if (run.Cells.Count == 0 || destinations.Count == 0) { if (!(everywhere >= run.StartedUtc)) everywhere = run.StartedUtc; continue; }
            var done = run.Cells.Where(c => c.Status is BackupRunStatus.Success or BackupRunStatus.Warning).ToList();
            var reachedAll = done.Select(c => (c.DestinationName, c.StorageName.ToLowerInvariant())).Distinct().Count() >= destinations.Count;
            foreach (var part in done)
            {
                if (!latest.TryGetValue(part.SourcePath, out var at)) continue;
                var when = part.BackedUpUtc ?? run.StartedUtc;
                IEnumerable<string> to = part.DestinationId is { Length: > 0 } id ? [Backup.TargetKey(id, part.StorageName)] : reachedAll ? destinations : [];
                foreach (var destination in to)
                    if (!(erased.TryGetValue(destination, out var gone) && gone >= when) && !(at.TryGetValue(destination, out var known) && known >= when)) at[destination] = when;
            }
        }
        if (destinations.Count == 0 || latest.Count == 0) return everywhere;
        DateTime? oldest = DateTime.MaxValue;
        foreach (var at in latest.Values)
            foreach (var destination in destinations)
                oldest = at.TryGetValue(destination, out var when) ? when < oldest ? when : oldest : null;
        return oldest is { } since && !(everywhere >= since) ? since : everywhere;
    }
}

/// <summary>The computer's time zone as it is now: .NET keeps the one it first
/// read, so a Backspace that stayed open went on in the zone it was started in
/// (review, 28 December 2026, U463).</summary>
internal static class LocalZone
{
    internal static string Current()
    {
        TimeZoneInfo.ClearCachedData();
        var zone = TimeZoneInfo.Local;
        return zone.Id + " (UTC" + (zone.BaseUtcOffset < TimeSpan.Zero ? "-" : "+") + zone.BaseUtcOffset.ToString(@"hh\:mm", System.Globalization.CultureInfo.InvariantCulture) + ")";
    }
}

internal static class SchedulePlanner
{
    internal static DateTime? NextAfter(BackupSchedule schedule, DateTime utc)
        => schedule.ComputeNextFire(utc.ToLocalTime())?.ToUniversalTime();

    /// <summary>Destinations still waiting for the network stay waiting (U226).</summary>
    internal static void Advance(ScheduleState state, SchedulePlan plan, DateTime utc)
    {
        var old = state.Entries.GetValueOrDefault(plan.Key);
        state.Set(plan.Key, NextAfter(plan.Schedule, utc) is { } next
            ? new(next, plan.Timing, Pending: old?.Pending, PendingSinceUtc: old?.PendingSinceUtc, PendingNeedsChange: old?.PendingNeedsChange ?? false,
                CleanupPending: old?.CleanupPending, CleanupTriedUtc: old?.CleanupTriedUtc)
            : null);
    }

    /// <summary>Unreachable destinations are tried again a day later at the
    /// latest, when no network change came first (U226).</summary>
    internal static readonly TimeSpan PendingLongestWait = TimeSpan.FromDays(1);

    /// <summary>Plans due now, earliest first. New and changed schedules start
    /// from their next time; disabled, snoozed and (without catch-up) late
    /// slots are passed over rather than run later.</summary>
    /// <param name="networkChangedUtc">When Windows last reported a network
    /// change: destinations that couldn't be reached are tried again after it.</param>
    internal static List<SchedulePlan> Due(IReadOnlyList<SchedulePlan> plans, ScheduleState state, DateTime nowUtc,
        DateTime networkChangedUtc = default)
    {
        var due = new List<(SchedulePlan Plan, DateTime At)>();
        foreach (var plan in plans)
        {
            var entry = state.Entries.GetValueOrDefault(plan.Key);
            if (entry is null || entry.Timing != plan.Timing)
            {
                Advance(state, plan, nowUtc);
                if (entry is null || state.Entries.GetValueOrDefault(plan.Key) is not { } moved) continue;
                // A run still going, or cut short and to be resumed, is not
                // the schedule's next time: it stays (U463). Before, the
                // update that changed "every N hours" forgot the backup it
                // had just stopped.
                var slot = ScheduleSlots.Of(entry);
                if (slot != ScheduleSlot.Idle)
                    moved = ScheduleSlots.In(slot == ScheduleSlot.ResumeDue ? moved with { NextUtc = entry.NextUtc } : moved, slot, entry.RunningSlotUtc);
                // Due while Backspace was closed for that same update.
                else if (entry.NextUtc <= nowUtc && plan.TimingBefore == entry.Timing) moved = moved with { NextUtc = entry.NextUtc };
                state.Set(plan.Key, moved);
                entry = moved;
            }
            // Saved while the clock was ahead: its next time is this
            // schedule's next one, not one that far away (U463).
            if (NextAfter(plan.Schedule, nowUtc) is { } usual && entry.NextUtc - usual > TimeSpan.FromDays(1))
            {
                Advance(state, plan, nowUtc);
                if (state.Entries.GetValueOrDefault(plan.Key) is not { } corrected) continue;
                entry = corrected;
            }
            if (entry.NextUtc > nowUtc)
            {
                // Network destinations left waiting run on their own (U226).
                if (plan.Kind == ScheduledTaskKind.Backup && entry.Pending is { Length: > 0 } pending
                    && plan.Backup.Enabled && !(plan.Schedule.PausedUntilUtc > nowUtc)
                    && (!entry.PendingNeedsChange || networkChangedUtc > (entry.PendingSinceUtc ?? DateTime.MinValue)
                        || nowUtc - (entry.PendingSinceUtc ?? DateTime.MinValue) >= PendingLongestWait))
                    due.Add((plan with { OnlyTargets = pending }, entry.PendingSinceUtc ?? nowUtc));
                // A cleanup that waited for its destinations (U414): after a
                // network change, or a day after it was last tried. When the
                // backup itself is due, its own cleanup runs instead.
                if (plan.Kind == ScheduledTaskKind.Backup && entry.CleanupPending is { Length: > 0 } cleanup
                    && plan.Backup.Enabled && plan.Backup.PruneSchedule is null && !(plan.Schedule.PausedUntilUtc > nowUtc)
                    && (networkChangedUtc > (entry.CleanupTriedUtc ?? DateTime.MinValue)
                        || nowUtc - (entry.CleanupTriedUtc ?? DateTime.MinValue) >= PendingLongestWait))
                    due.Add((plan with { Kind = ScheduledTaskKind.Prune, OnlyTargets = cleanup, CleanupCatchUp = true }, entry.CleanupTriedUtc ?? nowUtc));
                continue;
            }
            // A missed run always runs as soon as possible (U226: "Who would
            // not want that?").
            if (!plan.Backup.Enabled || plan.Schedule.PausedUntilUtc > nowUtc) Advance(state, plan, nowUtc);
            else due.Add((plan, entry.NextUtc));
        }
        var current = plans.Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var key in state.Entries.Keys.Where(k => !current.Contains(k)).ToList()) state.Set(key, null);
        return due.OrderBy(d => d.At).Select(d => d.Plan).ToList();
    }
}

/// <summary>Runs due schedules, in the tray app or, with administrator access,
/// in the background service. Between runs it only sleeps: it wakes at the
/// next due time, or after at most a minute so that sleep, hibernation and
/// clock changes are noticed. A due run waits while its conditions (power,
/// network, Quit) are not met, then runs once.
///
/// <para>With <see cref="Options.MaxParallel"/> above one, due plans start
/// together (U156): how many back up at once is then up to "Backups at once
/// per destination" and "in total" (<see cref="RepositoryAccess"/>), and the
/// ones waiting say "Queued". Otherwise one runs at a time.</para></summary>
internal sealed class ScheduleLoop(ScheduleLoop.Options options)
{
    internal sealed record Options(
        string StatePath,
        // Null while schedules cannot be read or are waiting for settings.
        Func<IReadOnlyList<SchedulePlan>?> Plans,
        // False when the run was not admitted, so it stays due.
        Func<SchedulePlan, CancellationToken, Task<bool>> Run,
        // A reason the plan must wait, or null.
        Func<SchedulePlan, string?> Blocked,
        Func<bool> OnBattery,
        Func<DateTime>? UtcNow = null,
        TimeSpan? MaxSleep = null,
        TimeSpan? PowerCheck = null,
        // Plans started at once; one when not given.
        Func<int>? MaxParallel = null,
        // True while the connection is metered; null where it can't be told.
        Func<bool>? Metered = null,
        // A backup's run history, for its checks (U266, U268); none when not given.
        Func<Backup, IReadOnlyList<RunRecord>>? History = null,
        // How long a scheduled run may last (Settings, U283); each schedule's
        // own limit when not given.
        Func<TimeSpan>? LongestRun = null,
        // How long a run keeps going on battery before it stops (U312);
        // ScheduleConditions.BatteryGrace when not given.
        TimeSpan? BatteryGrace = null,
        // Backups started from the window whose process ended without
        // finishing them (U312): resumed like a scheduled run cut short,
        // then forgotten (Claimed) so they resume once.
        Func<IReadOnlyList<string>>? AbandonedRuns = null,
        Action<string>? Claimed = null,
        // Whether the computer has a network; ScheduleConditions.NetworkAvailable when not given.
        Func<bool>? Online = null,
        // The computer's time zone; LocalZone.Current when not given.
        Func<string>? Zone = null);

    private readonly SemaphoreSlim _wake = new(0, 1);
    private TaskCompletionSource _signal = NewSignal();
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The run in progress on this flow says it completed (U185).</summary>
    private static readonly AsyncLocal<StrongBox> Outcome = new();
    private sealed class StrongBox
    {
        public bool Completed;
        /// <summary>The run said which network destinations wait (U226).</summary>
        public bool Reported;
        public string[]? Waiting;
        public bool WaitingNeedsChange;
        /// <summary>Why the run did not start, when the runner said.</summary>
        public string? NotStarted;
        /// <summary>Stopped to be resumed: for an update (U322).</summary>
        public bool Interrupted;
        /// <summary>Stopped by Quit, while this process may live on (U463).</summary>
        public bool Quit;
        /// <summary>The run said whose cleanup waits and whose ran (U414).</summary>
        public bool CleanupReported;
        public string[]? CleanupWaiting;
        public string[]? CleanupRan;
    }

    /// <summary>Called by a backup or cleanup run: these destinations'
    /// cleanup could not reach them and waits; those ran (U414).</summary>
    internal static void ReportCleanup(IEnumerable<string> waiting, IEnumerable<string> ran)
    {
        if (Outcome.Value is not { } box) return;
        box.CleanupReported = true;
        box.CleanupWaiting = waiting.Distinct(StringComparer.Ordinal).ToArray();
        box.CleanupRan = ran.Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>Called by a backup run: these network destinations wait for
    /// the network (U226); <paramref name="needsChange"/> when they couldn't
    /// be reached although it seemed available.</summary>
    internal static void ReportWaiting(IEnumerable<string> targetKeys, bool needsChange)
    {
        if (Outcome.Value is not { } box) return;
        box.Reported = true;
        box.Waiting = targetKeys.Distinct(StringComparer.Ordinal).ToArray();
        box.WaitingNeedsChange = needsChange;
    }

    private string? _zone;
    private long _networkChangedTicks;
    private bool _wasOffline;

    /// <summary>The network came back since the last look: a network change,
    /// on every system. Windows also says so at once (ScheduleSignals); macOS
    /// and Linux are looked at each minute, so a cleanup or destination
    /// waiting for the network runs within a minute of its return there too
    /// (U414), not a day later.</summary>
    private void NoticeNetworkReturn()
    {
        bool online;
        try { online = options.Online?.Invoke() ?? ScheduleConditions.NetworkAvailable(); }
        catch (Exception ex) { Log.Debug(ex, "Could not tell whether the network is there"); return; }
        if (online && _wasOffline) Interlocked.Exchange(ref _networkChangedTicks, Now().Ticks);
        _wasOffline = !online;
    }

    /// <summary>Windows reported a network change: wake, and try again the
    /// destinations that couldn't be reached (U226).</summary>
    internal void NetworkChanged()
    {
        Interlocked.Exchange(ref _networkChangedTicks, Now().Ticks);
        Wake();
    }

    /// <summary>Called by the run itself once it has completed (succeeded,
    /// or finished with warnings): a battery or metered connection that
    /// begins right after it then doesn't run it again (U185, owner,
    /// 11 November 2026: "Yes do it").</summary>
    /// <summary>Called by a runner that refuses a plan: why it did not
    /// start. The owner's log of 27 November 2026 read "paused (Quit)" for a
    /// check refused because its backup's previous check was still running.</summary>
    internal static void ReportNotStarted(string why)
    {
        if (Outcome.Value is { } box) box.NotStarted = why;
    }

    internal static void ReportCompleted()
    {
        if (Outcome.Value is { } box) box.Completed = true;
    }

    /// <summary>Called by a backup run stopped to be resumed: Backspace
    /// stopping for an update (U322). Its slot stays marked, as when Quit
    /// cuts it short, and the schedule resumes it at the next start.</summary>
    internal static void ReportInterrupted()
    {
        if (Outcome.Value is { } box) box.Interrupted = true;
    }

    /// <summary>Called by a backup run that Quit stopped: it is due at once,
    /// and starts when Quit's pause ends. The macOS and Linux background
    /// service lives on after Quit, so the slot marked for its next start
    /// waited until the next scheduled time (review, 29 December 2026, U463).</summary>
    internal static void ReportQuit()
    {
        if (Outcome.Value is { } box) box.Quit = true;
    }

    /// <summary>Backspace stops for an update (U322, owner 5 December 2026: a
    /// data check started the moment the backup stopped for the update, and
    /// the update waited for it): nothing new starts until it restarts, or
    /// until you choose not to update after all.</summary>
    internal static volatile bool HeldForUpdate;
    // Guards the saved state file and the two dictionaries: parallel runs end
    // on their own threads.
    private readonly object _sync = new();
    private readonly Dictionary<string, string> _waiting = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task> _running = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _notStarted = new(StringComparer.Ordinal);
    /// <summary>The backup each check last followed (U266): once per backup,
    /// even when the try recorded nothing.</summary>
    private readonly Dictionary<string, DateTime> _followed = new(StringComparer.Ordinal);
    private TimeSpan MaxSleep => options.MaxSleep ?? TimeSpan.FromMinutes(1);
    private TimeSpan RetrySleep => MaxSleep < TimeSpan.FromMinutes(1) ? MaxSleep : TimeSpan.FromMinutes(1);
    private DateTime Now() => options.UtcNow?.Invoke() ?? DateTime.UtcNow;
    private static Serilog.ILogger Log => AppLogger.For<ScheduleLoop>();

    /// <summary>Re-read schedules now, after a settings change.</summary>
    internal void Wake()
    {
        // A running backup's power watch looks again too (U185).
        Interlocked.Exchange(ref _signal, NewSignal()).TrySetResult();
        try { if (_wake.CurrentCount == 0) _wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    /// <summary>Runs cut short for an update that is then called off (guarded
    /// by <see cref="_sync"/>).</summary>
    private readonly HashSet<string> _calledOff = new(StringComparer.Ordinal);

    /// <summary>The update that stopped the runs isn't installed after all:
    /// they resume now, as at the next start of Backspace. One was marked to
    /// resume and waited for its next scheduled time, a day for a daily backup
    /// (review, 28 December 2026, U463). One still stopping resumes once it
    /// has ended.</summary>
    internal void ResumeStoppedForUpdate()
    {
        lock (_sync)
            foreach (var (key, entry) in ScheduleState.Load(options.StatePath).Entries)
                if (ScheduleSlots.Of(entry) is ScheduleSlot.Running or ScheduleSlot.Resuming) _calledOff.Add(key);
        Wake();
    }

    /// <summary>Called under the lock.</summary>
    private void ResumeCalledOff(ScheduleState state, DateTime now)
    {
        foreach (var key in _calledOff.Where(k => !_running.ContainsKey(k)).ToList())
        {
            _calledOff.Remove(key);
            if (state.Entries.GetValueOrDefault(key) is not { } entry || ScheduleSlots.Of(entry) != ScheduleSlot.Running
                || ScheduleSlots.AtStart(entry, now) is not { } moved) continue;
            state.Set(key, moved);
            Log.Information("A backup ({Key}) was stopped for an update that isn't installed; it is resumed now", key);
        }
    }

    internal async Task RunAsync(CancellationToken stop)
    {
        ResumeInterruptedRuns();
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var sleep = MaxSleep;
                try { sleep = await TickAsync(stop).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                catch (Exception ex) { Log.Warning(ex, "Checking scheduled backups failed; trying again shortly"); sleep = RetrySleep; }
                if (sleep <= TimeSpan.Zero) continue;
                try { await _wake.WaitAsync(sleep, stop).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
        finally
        {
            // Runs started together end before the loop does, each saving
            // how it ended (a run cut short is resumed later).
            Task[] left;
            lock (_sync) left = _running.Values.ToArray();
            try { await Task.WhenAll(left).ConfigureAwait(false); } catch { /* Each run logged its own failure. */ }
        }
    }

    /// <summary>Starts due plans and returns how long to sleep: at most one,
    /// awaited, unless <see cref="Options.MaxParallel"/> allows more.</summary>
    internal async Task<TimeSpan> TickAsync(CancellationToken stop)
    {
        // Settings unreadable or not yet approved: an unusual state, looked at
        // again each minute rather than once a day.
        if (options.Plans() is not { } plans) return RetrySleep;
        if (HeldForUpdate) return RetrySleep;
        NoticeNetworkReturn();
        var parallel = Math.Max(1, options.MaxParallel?.Invoke() ?? 1);
        ScheduleState state;
        DateTime now;
        List<SchedulePlan> due;
        var zone = options.Zone?.Invoke() ?? LocalZone.Current();
        lock (_sync)
        {
            state = ScheduleState.Load(options.StatePath);
            now = Now();
            ResumeCalledOff(state, now);
            // The computer moved to another time zone: "daily at 20:00" is
            // the new one's from now on. What is due stays due (U463).
            if (_zone is not null && _zone != zone)
            {
                Log.Information("The time zone changed from {From} to {To}: the next runs follow it", _zone, zone);
                foreach (var plan in plans)
                    if (state.Entries.GetValueOrDefault(plan.Key) is { ResumeDue: false, RunningSlotUtc: null } entry && entry.NextUtc > now && !_running.ContainsKey(plan.Key))
                        SchedulePlanner.Advance(state, plan, now);
            }
            _zone = zone;
            ResumeAbandonedRuns(state, plans, now);
            var networkChanged = new DateTime(Interlocked.Read(ref _networkChangedTicks), DateTimeKind.Utc);
            due = SchedulePlanner.Due(plans, state, now, networkChanged)
                .Where(p => !_running.ContainsKey(p.Key)
                    // Not beside its backup, which runs the cleanup itself (U414).
                    && !(p.CleanupCatchUp && _running.ContainsKey(ScheduleState.BackupKey(p.Backup.Id)))).ToList();
            if (options.History is { } history) PlanChecks(plans, state, now, due, history, networkChanged);
            state.Save();
            foreach (var key in _waiting.Keys.Where(k => due.All(p => p.Key != k)).ToList()) _waiting.Remove(key);
        }
        var leftDue = false;
        foreach (var plan in due)
        {
            if (options.Blocked(plan) is { } reason)
            {
                lock (_sync)
                {
                    if (_waiting.GetValueOrDefault(plan.Key) != reason)
                        Log.Information("{Name} ({Kind}) is due and waits: {Reason}", plan.Backup.Name, plan.Kind, reason);
                    _waiting[plan.Key] = reason;
                }
                leftDue = true;
                continue;
            }
            bool paused;
            lock (_sync) paused = _waiting.GetValueOrDefault(plan.Key) == "paused";
            if (parallel == 1)
            {
                if (await RunOneAsync(plan, now, stop, quiet: paused).ConfigureAwait(false))
                {
                    lock (_sync) _waiting.Remove(plan.Key);
                    return TimeSpan.Zero;
                }
                NotAdmitted(plan, paused);
                leftDue = true;
                continue;
            }
            lock (_sync)
            {
                if (_running.Count >= parallel) { leftDue = true; break; }
                // Not awaited: the next due plan starts too. Its end wakes
                // the loop, so a plan left waiting is looked at again.
                _running[plan.Key] = RunInBackgroundAsync(plan, now, stop, paused);
            }
        }
        // Something due waits (for power, the network, a free turn): a change
        // there wakes the loop. The others keep their own times: this slept a
        // day for them too, so one backup waiting for its network held up
        // every later one (review, 28 December 2026, U463).
        if (leftDue) return NextAmongTheOthers(now);
        List<ScheduleState.Entry> entries;
        // A plan still running is left out: its time, once passed, made the
        // loop wake every second until it ended, re-reading the schedule and
        // every backup's history each time (review, 30 November 2026). Its
        // end wakes the loop.
        lock (_sync) entries = ScheduleState.Load(options.StatePath).Entries
            .Where(e => !_running.ContainsKey(e.Key)).Select(e => e.Value).ToList();
        var next = entries.SelectMany(e => LooksAgainAt(e, now)).Cast<DateTime?>().Min();
        return next is { } at ? Until(at, now) : MaxSleep;
    }

    /// <summary>The next time worth waking for besides what is due and waits
    /// already: that one is woken for by what it waits for.</summary>
    private TimeSpan NextAmongTheOthers(DateTime now)
    {
        lock (_sync)
        {
            var next = ScheduleState.Load(options.StatePath).Entries.Where(e => !_running.ContainsKey(e.Key))
                .SelectMany(e => LooksAgainAt(e.Value, now)).Where(at => at > now).Cast<DateTime?>().Min();
            return next is { } at ? Until(at, now) : MaxSleep;
        }
    }

    /// <summary>A schedule's own next time, and when a destination that
    /// couldn't be reached (U226) or a cleanup waiting for one (U414) is
    /// tried again. Once that has passed without a try (the backup is snoozed,
    /// or has its own cleanup schedule), something else wakes the loop: it
    /// looked again every second (U463).</summary>
    private static IEnumerable<DateTime> LooksAgainAt(ScheduleState.Entry entry, DateTime now)
    {
        yield return entry.NextUtc;
        if (entry is { Pending.Length: > 0, PendingNeedsChange: true, PendingSinceUtc: { } since } && since + SchedulePlanner.PendingLongestWait is var again && again > now) yield return again;
        if (entry is { CleanupPending.Length: > 0, CleanupTriedUtc: { } tried } && tried + SchedulePlanner.PendingLongestWait is var cleanup && cleanup > now) yield return cleanup;
    }

    private TimeSpan Until(DateTime at, DateTime now)
        => at - now is var wait && wait < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : wait > MaxSleep ? MaxSleep : wait;

    /// <summary>Scheduled backups passed over after a recent complete one
    /// (U400), checks after their backup (U266) and scheduled checks passed
    /// over after a recent pass (U268). Called under the lock.</summary>
    private void PlanChecks(IReadOnlyList<SchedulePlan> plans, ScheduleState state, DateTime now, List<SchedulePlan> due,
        Func<Backup, IReadOnlyList<RunRecord>> history, DateTime networkChangedUtc)
    {
        var read = new Dictionary<string, IReadOnlyList<RunRecord>>(StringComparer.Ordinal);
        IReadOnlyList<RunRecord>? HistoryOf(Backup backup)
        {
            if (read.TryGetValue(backup.Id, out var known)) return known;
            // A run dated later than now was made while the clock was ahead:
            // it stands for no scheduled time (U463).
            try { return read[backup.Id] = history(backup) is var all && all.Any(r => BackupTiming.InTheFuture(r, now)) ? all.Where(r => !BackupTiming.InTheFuture(r, now)).ToList() : all; }
            catch (Exception ex) { Log.Warning(ex, "Could not read {Name}'s history for its checks", backup.Name); return null; }
        }
        foreach (var plan in due.Where(p => p is { Kind: ScheduledTaskKind.Backup, Check: null }).ToList())
        {
            // A backup cut short is resumed whatever ran before it (U131).
            if (state.Entries.GetValueOrDefault(plan.Key) is not { } entry || ScheduleSlots.Of(entry) == ScheduleSlot.ResumeDue) continue;
            if (HistoryOf(plan.Backup) is not { } runs || BackupTiming.RanRecently(plan.Backup, plan.Schedule, runs, entry.NextUtc) is not { } ran) continue;
            Log.Information("The scheduled backup of {Name} at {Due:u} is passed over: a complete backup started at {Ran:u}, less than half its period before",
                plan.Backup.Name, entry.NextUtc, ran);
            SchedulePlanner.Advance(state, plan, now);
            due.Remove(plan);
        }
        foreach (var plan in due.Where(p => p is { Kind: ScheduledTaskKind.Check, Check: not null }).ToList())
        {
            var dueAt = state.Entries.GetValueOrDefault(plan.Key)?.NextUtc ?? now;
            if (HistoryOf(plan.Backup) is not { } runs || CheckTiming.PassedRecently(plan.Backup, plan.Check!, runs, dueAt) is not { } passed) continue;
            Log.Information("The scheduled {Check} for {Name} of {Due:u} is passed over: it passed at {Passed:u}, less than half its period before",
                plan.Check!.Title, plan.Backup.Name, dueAt, passed);
            SchedulePlanner.Advance(state, plan, now);
            due.Remove(plan);
        }
        foreach (var plan in plans)
        {
            if (plan is not { Kind: ScheduledTaskKind.Check, Check: { } check } || _running.ContainsKey(plan.Key) || due.Any(p => p.Key == plan.Key)
                || !plan.Backup.Enabled || plan.Backup.Schedule.PausedUntilUtc > now || plan.Schedule.PausedUntilUtc > now) continue;
            if (HistoryOf(plan.Backup) is not { } runs) continue;
            if (CheckTiming.FollowUp(plan.Backup, check, runs, now, options.LongestRun?.Invoke()) is { } follow)
            {
                if (_followed.GetValueOrDefault(plan.Key) == follow.BackupUtc) continue;
                due.Add(plan with { FollowUp = follow.Why, FollowsUtc = follow.BackupUtc, OnlyTargets = follow.Only });
            }
            // Waited for a network destination: after a network change or a
            // day, as a waiting cleanup (U414, U416).
            else if (CheckTiming.AfterNetworkWait(plan.Backup, check, runs, now, networkChangedUtc) is { } again
                && _followed.GetValueOrDefault(plan.Key) != again.WaitedUtc)
                due.Add(plan with { FollowUp = again.Why, FollowsUtc = again.WaitedUtc, AfterNetworkWait = true, OnlyTargets = again.Only });
        }
    }

    /// <summary>Cancels <paramref name="run"/> once <paramref name="limit"/>
    /// has passed, however long: Settings allows up to a year (U283), and a
    /// single timer stops at about 24 days. Until disposed.</summary>
    internal static IDisposable StopAfter(CancellationTokenSource run, TimeSpan limit)
    {
        var watch = new CancellationTokenSource();
        // Awake time (U330): a laptop hibernated over the weekend does not
        // use up a run's time limit while it sleeps.
        var started = SleepWake.Awake();
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var left = limit - (SleepWake.Awake() - started);
                    if (left <= TimeSpan.Zero) { try { run.Cancel(); } catch (ObjectDisposedException) { } return; }
                    await Task.Delay(left < TimeSpan.FromDays(1) ? left : TimeSpan.FromDays(1), watch.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
        });
        return new Watch(watch);
    }

    private sealed class Watch(CancellationTokenSource watch) : IDisposable
    {
        public void Dispose() { watch.Cancel(); watch.Dispose(); }
    }

    private void NotAdmitted(SchedulePlan plan, bool paused)
    {
        // Not admitted (Quit): it stays due. Wait like any blocked run;
        // retrying at once would spin until the pause ends.
        string? why;
        lock (_sync) { _notStarted.Remove(plan.Key, out why); _waiting[plan.Key] = "paused"; }
        if (!paused) Log.Information("{Name} ({Kind}) is due and waits: {Reason}", plan.Backup.Name, plan.Kind, why ?? "automatic backups are paused (Quit)");
    }

    private async Task RunInBackgroundAsync(SchedulePlan plan, DateTime now, CancellationToken stop, bool quiet)
    {
        await Task.Yield();
        var ran = false;
        try { ran = await RunOneAsync(plan, now, stop, quiet).ConfigureAwait(false); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) { Log.Error(ex, "The scheduled {Kind} for {Name} could not run", plan.Kind, plan.Backup.Name); }
        finally
        {
            lock (_sync)
            {
                _running.Remove(plan.Key);
                if (ran) _waiting.Remove(plan.Key);
            }
        }
        if (!ran) NotAdmitted(plan, quiet);
        else Wake();
    }

    /// <summary>False when the run was not admitted and stays due.</summary>
    private async Task<bool> RunOneAsync(SchedulePlan plan, DateTime now, CancellationToken stop, bool quiet)
    {
        // Record the start first, with the slot being run. A crash, power loss,
        // restart or Quit during the run leaves it recorded, and the next
        // launch resumes it once (ResumeInterruptedRuns); a resumed slot cut
        // short again waits for the next scheduled time.
        ScheduleState.Entry previous;
        // Waiting network destinations (U226) and a check after its backup
        // (U266) run beside the schedule: its times stay as they are.
        var pendingRun = plan.OnlyTargets is not null || plan.FollowUp is not null;
        lock (_sync)
        {
            // Read again: a run that ended meanwhile saved its own outcome.
            var state = ScheduleState.Load(options.StatePath);
            // A check after its backup runs although its own schedule has no
            // next time (and so no entry): it threw here on every pass
            // (review, 30 November 2026).
            previous = state.Entries.GetValueOrDefault(plan.Key) ?? new ScheduleState.Entry(now, "");
            // Waiting network destinations run beside the schedule: the
            // regular time stays as it is (U226).
            if (!pendingRun)
            {
                SchedulePlanner.Advance(state, plan, now);
                if (plan.Kind == ScheduledTaskKind.Backup && state.Entries.GetValueOrDefault(plan.Key) is { } advanced)
                    state.Set(plan.Key, ScheduleSlots.Started(advanced, previous));
                state.Save();
            }
        }
        // A check after its backup that ran meanwhile, in the backup's own
        // turn (U283): nothing left to do.
        if (plan is { FollowUp: not null, AfterNetworkWait: false, Check: { } followed } && options.History is { } read)
        {
            IReadOnlyList<RunRecord>? runs = null;
            try { runs = read(plan.Backup); } catch (Exception ex) { Log.Warning(ex, "Could not read {Name}'s history for its checks", plan.Backup.Name); }
            if (runs is not null && CheckTiming.FollowUp(plan.Backup, followed, runs, Now(), options.LongestRun?.Invoke()) is null)
            {
                lock (_sync) _followed[plan.Key] = plan.FollowsUtc;
                return true;
            }
        }
        var ran = true;
        var outcome = new StrongBox();
        using var run = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var limit = options.LongestRun?.Invoke() ?? plan.Schedule.ExecutionTimeLimit;
        using var limited = limit > TimeSpan.Zero ? StopAfter(run, limit) : null;
        using var watching = new CancellationTokenSource();
        var power = StopsOnBattery(plan) ? WatchPowerAsync(plan, run, watching.Token) : Task.CompletedTask;
        try
        {
            if (quiet) Log.Debug("Trying the paused scheduled {Kind} for {Name} again", plan.Kind, plan.Backup.Name);
            else if (plan is { FollowUp: { } again, AfterNetworkWait: true }) Log.Information("Starting the {Check} for {Name} again: {Why}", plan.Check?.Title, plan.Backup.Name, again);
            else if (plan.FollowUp is { } why) Log.Information("Starting the {Check} for {Name} after its backup: {Why}", plan.Check?.Title, plan.Backup.Name, why);
            else Log.Information("Starting scheduled {Kind} for {Name}", plan.Kind, plan.Backup.Name);
            Outcome.Value = outcome;
            ran = await options.Run(plan, run.Token).ConfigureAwait(false);
            if (!ran && outcome.NotStarted is { } refusal) lock (_sync) _notStarted[plan.Key] = refusal;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
        catch (Exception ex) { Log.Error(ex, "The scheduled {Kind} for {Name} could not run", plan.Kind, plan.Backup.Name); }
        finally
        {
            watching.Cancel();
            await power.ConfigureAwait(false);
        }
        if (run.IsCancellationRequested && !stop.IsCancellationRequested && !watching.IsCancellationRequested)
            Log.Warning("Stopped the scheduled {Kind} for {Name}: it reached its time limit or the computer went on battery", plan.Kind, plan.Backup.Name);
        // Stopped (or found stopped) by its own conditions: on battery with
        // "stop if the computer switches to battery", or a metered connection
        // with "stop if the connection becomes metered". It stays due and runs
        // again once they are met (U185, owner, 11 November 2026: "stop any
        // check mid run ... and relaunch once all conditions are met"). A run
        // that completed is not run again, even when the condition began
        // just after it ended.
        // The conditions say why (U226): the battery, or for a run that only
        // uses the network, a metered connection or no network. A backup that
        // also has a local destination isn't cut: its network destinations
        // wait on their own (reported by the run).
        var cutByCondition = ran && !stop.IsCancellationRequested && !outcome.Completed
            && (StopsOnBattery(plan) && options.OnBattery()
                || options.Blocked(plan) is "the connection is metered" or "no network connection");
        if (cutByCondition)
            Log.Information("The scheduled {Kind} for {Name} stopped for its conditions (battery, metered connection or no connection); it runs again once they are met", plan.Kind, plan.Backup.Name);
        lock (_sync)
        {
            var after = ScheduleState.Load(options.StatePath);
            // A waiting cleanup tried again (U414): the backup's entry says
            // what still waits, and when it was tried.
            if (plan.CleanupCatchUp)
            {
                var backupKey = ScheduleState.BackupKey(plan.Backup.Id);
                if (ran && after.Entries.GetValueOrDefault(backupKey) is { } waited)
                    after.Set(backupKey, WithCleanup(waited, outcome, now, tried: true));
                after.Save();
                return ran;
            }
            if (pendingRun)
            {
                if (ran && plan.FollowUp is not null) _followed[plan.Key] = plan.FollowsUtc;
                // Only the waiting destinations ran: what still waits, if they
                // said; the regular time is untouched (U226).
                if (ran && plan.FollowUp is null && after.Entries.GetValueOrDefault(plan.Key) is { } current)
                {
                    var cut = !outcome.Completed && (cutByCondition || outcome.Quit || outcome.Interrupted || stop.IsCancellationRequested);
                    // Cut short by an update, Quit, a shutdown or its conditions:
                    // they still wait, and run as soon as they can. They were
                    // forgotten until the next regular time (review, 30 December
                    // 2026, U463). One that ended without saying anything (its
                    // worker could not start) is tried again after a network
                    // change or a day, not at once and for ever.
                    // All of them, also when it had already found one it could
                    // not reach: the others may not have had their turn.
                    if (cut) after.Set(plan.Key, current with { PendingNeedsChange = false });
                    else if (outcome.Reported || outcome.Completed) after.Set(plan.Key, WithPending(current, outcome, now));
                    else after.Set(plan.Key, current with { PendingSinceUtc = now, PendingNeedsChange = true });
                }
                if (ran && outcome.CleanupReported && after.Entries.GetValueOrDefault(plan.Key) is { } cleaned)
                    after.Set(plan.Key, WithCleanup(cleaned, outcome, now, tried: false));
                after.Save();
                return ran;
            }
            if (!ran) after.Set(plan.Key, previous);
            else if (cutByCondition || outcome.Quit) after.Set(plan.Key, ScheduleSlots.StoppedByConditions(previous));
            // Backspace itself stopping (Quit, Windows shutting down or
            // restarting) cut the run short: it stays marked, and is resumed
            // when the schedule starts again, a resume included.
            else if ((stop.IsCancellationRequested || outcome.Interrupted) && after.Entries.GetValueOrDefault(plan.Key) is { } cut
                && ScheduleSlots.Of(cut) is ScheduleSlot.Running or ScheduleSlot.Resuming)
                after.Set(plan.Key, ScheduleSlots.CutShort(cut, stopped: true)!);
            else
            {
                // Slots that passed during a long run are skipped, not queued.
                if (after.Entries.GetValueOrDefault(plan.Key) is { } entry && entry.NextUtc <= Now())
                    SchedulePlanner.Advance(after, plan, Now());
                // The run ended, whatever its outcome: it is no longer running.
                if (after.Entries.GetValueOrDefault(plan.Key) is { } finished)
                    after.Set(plan.Key, ScheduleSlots.Ended(finished));
            }
            // The destinations this run left waiting for the network (U226).
            if (ran && !cutByCondition && plan.Kind == ScheduledTaskKind.Backup && outcome.Reported
                && after.Entries.GetValueOrDefault(plan.Key) is { } ended)
                after.Set(plan.Key, WithPending(ended, outcome, now));
            // Its cleanup waits for destinations it could not reach, or ran (U414).
            if (ran && plan.Kind == ScheduledTaskKind.Backup && outcome.CleanupReported
                && after.Entries.GetValueOrDefault(plan.Key) is { } cleanedUp)
                after.Set(plan.Key, WithCleanup(cleanedUp, outcome, now, tried: false));
            after.Save();
        }
        return ran;
    }

    /// <summary>The destinations whose cleanup still waits (U414): those
    /// waiting before or now, less those whose cleanup ran. Tried now when it
    /// was tried again, or a cleanup has just begun to wait.</summary>
    private static ScheduleState.Entry WithCleanup(ScheduleState.Entry entry, StrongBox outcome, DateTime now, bool tried)
    {
        if (!outcome.CleanupReported) return tried ? entry with { CleanupTriedUtc = now } : entry;
        var waiting = outcome.CleanupWaiting ?? [];
        var pending = (entry.CleanupPending ?? []).Union(waiting, StringComparer.Ordinal)
            .Except(outcome.CleanupRan ?? [], StringComparer.Ordinal).ToArray();
        return pending.Length == 0 ? entry with { CleanupPending = null, CleanupTriedUtc = null }
            : entry with { CleanupPending = pending, CleanupTriedUtc = tried || waiting.Length > 0 ? now : entry.CleanupTriedUtc };
    }

    private static ScheduleState.Entry WithPending(ScheduleState.Entry entry, StrongBox outcome, DateTime now)
        => outcome.Waiting is { Length: > 0 } waiting
            ? entry with { Pending = waiting, PendingSinceUtc = now, PendingNeedsChange = outcome.WaitingNeedsChange }
            : entry with { Pending = null, PendingSinceUtc = null, PendingNeedsChange = false };

    /// <summary>A backup cut short by a crash, a power loss, a restart,
    /// Windows shutting down or Quit is due again at once, whatever "Catch up
    /// missed runs" says: it isn't a missed run. Before, it waited until the
    /// next scheduled time, usually the next day (U131, 4 November 2026: the
    /// PC went down during the night). A resume cut short isn't resumed.</summary>
    internal void ResumeInterruptedRuns()
    {
        var state = ScheduleState.Load(options.StatePath);
        var now = Now();
        foreach (var (key, entry) in state.Entries.ToList())
        {
            if (ScheduleSlots.AtStart(entry, now) is not { } moved) continue;
            state.Set(key, moved);
            if (ScheduleSlots.Of(entry) == ScheduleSlot.Running) Log.Information("A backup ({Key}) was cut short; it is resumed now", key);
            else Log.Information("A resumed backup ({Key}) was cut short again; it waits for its next scheduled time", key);
        }
        state.Save();
    }

    /// <summary>A backup you started from the window, cut short by a restart,
    /// a crash or Windows shutting down (U312, 5 December 2026: a tester's
    /// first backup stopped at 59% by a restart at 2:42 AM waited until 8 PM)
    /// is due at once, like a scheduled run cut short. Only by the schedule
    /// that runs that backup: the window's, or the background service's.</summary>
    private void ResumeAbandonedRuns(ScheduleState state, IReadOnlyList<SchedulePlan> plans, DateTime now)
    {
        if (options.AbandonedRuns is null) return;
        IReadOnlyList<string> abandoned;
        try { abandoned = options.AbandonedRuns(); }
        catch (Exception ex) { Log.Warning(ex, "Could not read the backups started from the window that were cut short"); return; }
        foreach (var backupId in abandoned)
        {
            var key = ScheduleState.BackupKey(backupId);
            // Automatic backups off or snoozed: the window resumes it as a
            // run you queued (U316); the schedule would pass over it.
            if (plans.FirstOrDefault(p => p.Key == key) is not { } plan || !ResumesOnSchedule(plan.Backup, now)
                || state.Entries.GetValueOrDefault(key) is not { } entry) continue;
            if (ScheduleSlots.ResumeNow(entry, now) is { } resumed) state.Set(key, resumed);
            Log.Information("A backup you started ({Key}) was cut short; it is resumed now", key);
            try { options.Claimed?.Invoke(backupId); }
            catch (Exception ex) { Log.Warning(ex, "Could not forget the backup started from the window that was cut short ({Key})", key); }
        }
    }

    /// <summary>The schedule resumes this backup when it is cut short: its
    /// automatic backups are on and not snoozed. Otherwise the schedule passes
    /// over its slots, so a resume set there would be lost (U316).</summary>
    internal static bool ResumesOnSchedule(Backup backup, DateTime nowUtc)
        => backup.Enabled && !(backup.Schedule.PausedUntilUtc > nowUtc);

    /// <summary>"Stop mid-run if the computer switches to battery" is the
    /// backup's, for its checks and cleanup too (U220: the editor says so; a
    /// check's own copy, made when it was added, no longer decides).</summary>
    internal static bool StopsOnBattery(SchedulePlan plan) => ScheduleConditions.OnlyOnAcPower(plan);

    private async Task WatchPowerAsync(SchedulePlan plan, CancellationTokenSource run, CancellationToken finished)
    {
        try
        {
            // Event-based (U185, owner, 12 November 2026: "Windows does expose
            // power switch events"): Windows' power notification wakes the
            // loop, which wakes this watch. Without notifications (another
            // system, or Windows refused them) it looks every 30 seconds.
            var fallback = options.PowerCheck ?? (ScheduleConditions.PowerEventsArrive ? ScheduleConditions.LongestSleep : TimeSpan.FromSeconds(30));
            while (true)
            {
                var signal = Volatile.Read(ref _signal).Task;
                await Task.WhenAny(signal, Task.Delay(fallback, finished)).ConfigureAwait(false);
                finished.ThrowIfCancellationRequested();
                if (!options.OnBattery()) continue;
                // A brief switch to battery doesn't stop it (U312).
                var grace = options.BatteryGrace ?? ScheduleConditions.BatteryGrace;
                if (grace > TimeSpan.Zero)
                {
                    Log.Information("The computer is on battery: the scheduled {Kind} for {Name} stops if it still is in {Grace}", plan.Kind, plan.Backup.Name, HumanFormat.Duration(grace));
                    if (!await ScheduleConditions.StaysOnBatteryAsync(options.OnBattery, grace, finished).ConfigureAwait(false))
                    {
                        Log.Information("Plugged in again: the scheduled {Kind} for {Name} carries on", plan.Kind, plan.Backup.Name);
                        continue;
                    }
                }
                Log.Information("Stopping the scheduled {Kind} for {Name}: the computer is on battery", plan.Kind, plan.Backup.Name);
                run.Cancel();
                return;
            }
        }
        catch (OperationCanceledException) { }
    }
}

/// <summary>Conditions shared by the tray app and the background service.</summary>
internal static class ScheduleConditions
{
    internal static string? Blocked(SchedulePlan plan, IEnumerable<Destination> destinations, Func<bool> onBattery, Func<bool> networkAvailable,
        Func<bool>? metered = null)
    {
        var list = destinations as IReadOnlyCollection<Destination> ?? destinations.ToList();
        // Another computer backs up from these settings (U306).
        if (ComputerClaim.OtherComputer() is { } other) return $"{other} backs up from these settings; this computer only restores";
        if (OnlyOnAcPower(plan) && onBattery()) return "the computer is on battery";
        // A run with something to do on this computer isn't held back by the
        // network: its network destinations wait on their own (U226).
        if (!UsesOnlyNetwork(plan, list)) return null;
        if (!networkAvailable()) return "no network connection";
        if (UnmeteredOnly(plan) && metered?.Invoke() == true) return "the connection is metered";
        return null;
    }

    /// <summary>"Run only while on AC power": the backup's, or a check's own (U226).</summary>
    internal static bool OnlyOnAcPower(SchedulePlan plan) => plan is { Kind: ScheduledTaskKind.Check, Schedule.OwnConditions: true }
        ? plan.Schedule.SkipOnBattery : plan.Backup.Schedule.SkipOnBattery;

    /// <summary>"Run only while on an unmetered connection": the backup's, or a check's own (U226).</summary>
    internal static bool UnmeteredOnly(SchedulePlan plan) => plan is { Kind: ScheduledTaskKind.Check, Schedule.OwnConditions: true }
        ? plan.Schedule.UnmeteredOnly : plan.Backup.WaitForUnmeteredNetwork;

    /// <summary>Everything this run does is over the network. A backup's run
    /// of its waiting destinations counts only those. A check also checks
    /// its local destinations while the network ones wait for the next backup
    /// there (U174, U226); cleanup covers every destination, so one network
    /// destination is enough to wait.</summary>
    internal static bool UsesOnlyNetwork(SchedulePlan plan, IEnumerable<Destination> destinations)
    {
        if (plan.Kind == ScheduledTaskKind.Prune) return plan.Backup.NeedsNetwork(destinations);
        if (plan.Kind == ScheduledTaskKind.Check && plan.OnlyTargets is null) return plan.Backup.OnlyNetwork(destinations);
        var targets = plan.OnlyTargets is { } only
            ? plan.Backup.Targets.Where(t => only.Contains(Backup.TargetKey(t.DestinationId, t.StorageName))).ToList()
            : plan.Backup.Targets;
        return targets.Count > 0 && targets.All(t => Backup.TargetNeedsNetwork(t, destinations));
    }

    /// <summary>True while Windows reports the connection as metered.</summary>
    internal static bool Metered()
    {
#if WINDOWS
        if (OperatingSystem.IsWindows()) return Platform.Windows.WindowsMeteredNetworkProbe.MeteredNow();
#endif
        // U331: Linux too (NetworkManager); macOS doesn't say.
        return Platform.Unix.UnixConditions.Metered() ?? false;
    }

    internal static bool NetworkAvailable()
    {
        try { return System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable(); }
        catch (System.Net.NetworkInformation.NetworkInformationException) { return true; }
    }

    /// <summary>How long the schedule sleeps at most between two looks (U185).
    /// On Windows it wakes for its next due time and for power, network and
    /// settings changes (ScheduleSignals), so a look a day only catches a
    /// missed notification. Elsewhere it still looks every minute (planned:
    /// event-based on macOS and Linux too).</summary>
    /// <summary>True once Windows has accepted the power-source notification:
    /// a switch to battery then wakes the schedule and its running backups.</summary>
    internal static volatile bool PowerEventsArrive;

    internal static TimeSpan LongestSleep => OperatingSystem.IsWindows() ? TimeSpan.FromDays(1) : TimeSpan.FromMinutes(1);

    /// <summary>How long a run with "Run only while on AC power" keeps going
    /// on battery before it stops (U312, 5 December 2026). On a tester's
    /// laptop a 9-second switch to battery stopped a first backup 2h 46m in;
    /// power was back before it even ended, and the run restarted reading all
    /// 87 GB it had already read. A real unplugging still stops it.</summary>
    internal static TimeSpan BatteryGrace = TimeSpan.FromMinutes(1);

    /// <summary>True when the computer stays on battery for all of
    /// <paramref name="grace"/>; false as soon as it is plugged in again.
    /// It looks every few seconds.</summary>
    internal static async Task<bool> StaysOnBatteryAsync(Func<bool> onBattery, TimeSpan grace, CancellationToken ct)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var look = TimeSpan.FromMilliseconds(Math.Clamp(grace.TotalMilliseconds / 24, 10, 5000));
        while (watch.Elapsed < grace)
        {
            if (!onBattery()) return false;
            await Task.Delay(look, ct).ConfigureAwait(false);
        }
        return onBattery();
    }

    internal static bool OnBattery()
    {
#if WINDOWS
        if (OperatingSystem.IsWindows())
            // ACLineStatus: 0 offline, 1 online, 255 unknown (desktops report online).
            return GetSystemPowerStatus(out var status) && status.ACLineStatus == 0;
#endif
        // U331: macOS and Linux too; before, never on battery there.
        return Platform.Unix.UnixConditions.OnBattery() ?? false;
    }

#if WINDOWS
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public int BatteryLifeTime, BatteryFullLifeTime;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
#endif
}
