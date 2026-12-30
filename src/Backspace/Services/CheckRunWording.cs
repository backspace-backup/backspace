using System;
using System.Collections.Generic;
using System.Linq;
using Backspace.Models;

namespace Backspace.Services;

/// <summary>What a check run says, in plain words (U179, 10 November 2026).
/// Before: "Check: 1 completed, 0 with warnings, 0 failed, 0 skipped across 1
/// parts in 1201.3s." Now: "Data sample (1 GiB) passed in 20 min 1 s."</summary>
internal static class CheckRunWording
{
    internal const string FullReadUnavailable =
        "The data check of all data was not started: this version of the backup engine can only read a sample. Nothing was read.";

    /// <summary>A run's status from its parts: any failure fails it; a part
    /// not done beside a part done makes it a warning.</summary>
    internal static BackupRunStatus StatusOf(IReadOnlyCollection<CellOutcome> cells)
    {
        var ok = cells.Count(c => c.Status == BackupRunStatus.Success);
        var warned = cells.Count(c => c.Status == BackupRunStatus.Warning);
        var failed = cells.Count(c => c.Status == BackupRunStatus.Failed);
        var skipped = cells.Count(c => c.Status == BackupRunStatus.Skipped);
        return failed > 0 ? BackupRunStatus.Failed
            : warned > 0 || ok > 0 && skipped > 0 ? BackupRunStatus.Warning
            : ok > 0 ? BackupRunStatus.Success
            : BackupRunStatus.Skipped;
    }

    /// <summary>"45s", "7m 50s", "1h 5m".</summary>
    internal static string Duration(TimeSpan d) => HumanFormat.Duration(d);

    internal static string Summary(BackupCheck check, RunRecord run, IReadOnlyCollection<string> waitingFor, bool metered, bool limitIgnored = false)
    {
        var took = Duration((run.EndedUtc ?? DateTime.UtcNow) - run.StartedUtc - run.QueuedFor);
        var waiting = run.Cells.Where(c => c.DestinationUnavailable).ToList();
        var done = run.Cells.Where(c => !c.DestinationUnavailable).ToList();
        string headline;
        if (metered)
            headline = $"{check.Title} stopped after {took}: the connection became metered (mobile or tethered).";
        else if (done.Count == 0 && waiting.Count > 0)
            headline = "";
        else if (done.FirstOrDefault(c => c.Status == BackupRunStatus.Failed) is { } failed)
            headline = $"{check.Title} did not pass{At(failed, done)}: {Reason(failed, check.Title)}";
        else if (done.Count > 0 && done.All(c => c.Status == BackupRunStatus.Success))
            headline = $"{check.Title} passed in {took}.";
        else if (done.FirstOrDefault(c => c.Status == BackupRunStatus.Warning) is { } warned)
            headline = $"{check.Title} finished with a warning{At(warned, done)} in {took}: {Reason(warned, check.Title)}";
        else if (done.Any(c => c.Status == BackupRunStatus.Success) && done.FirstOrDefault(c => c.Status == BackupRunStatus.Skipped) is { } partly)
            headline = $"{check.Title} passed at {Names(done.Where(c => c.Status == BackupRunStatus.Success).Select(Name))} in {took}, "
                + $"but was not done at {Names(done.Where(c => c.Status == BackupRunStatus.Skipped).Select(Name))}: {Reason(partly, check.Title)}";
        else if (done.FirstOrDefault(c => c.Status == BackupRunStatus.Skipped) is { } skipped)
            headline = $"{check.Title} was not done{At(skipped, done)}: {Reason(skipped, check.Title)}";
        else
            headline = $"{check.Title} did not run.";
        if (limitIgnored && headline.Length > 0)
            headline += " It read at most 1 GiB: this version of the backup engine does not apply another limit yet.";
        if (waitingFor.Count > 0)
            // Over the network it is tried again sooner, as a cleanup (U414, U416).
            headline += (headline.Length > 0 ? "\n" : "") + $"{check.Title} waits for {Names(waitingFor)}: it runs by itself "
                + (waiting.Count > 0 && waiting.All(c => c.WaitingFor is not null)
                    ? "when the network changes, a day later at the latest, or right after the next backup there."
                    : "right after the next backup there.");
        return headline;
    }

    /// <summary>The cleanup's summary, as before U179.</summary>
    internal static string CleanupSummary(RunRecord run, bool metered)
    {
        var duration = ((run.EndedUtc ?? DateTime.UtcNow) - run.StartedUtc).TotalSeconds;
        return $"Prune: {run.Cells.Count(c => c.Status == BackupRunStatus.Success)} completed, "
            + $"{run.Cells.Count(c => c.Status == BackupRunStatus.Warning)} with warnings, "
            + $"{run.Cells.Count(c => c.Status == BackupRunStatus.Failed)} failed, "
            + $"{run.Cells.Count(c => c.Status == BackupRunStatus.Skipped)} skipped "
            + $"across {run.Cells.Count} parts in {duration:F1}s{(metered ? " (aborted on metered network)" : "")}.";
    }

    /// <summary>Several checks run one after another (the command line):
    /// the worst status and each check's own line. Under the id of the check
    /// that decides it, as the combined record itself is not saved.</summary>
    internal static RunRecord Combine(Backup backup, IReadOnlyList<RunRecord> records) => Combine(backup.Id, backup.Name, records);

    /// <summary>What the background service's run left in the history: every
    /// check of a run asked for with --check, not its first one alone, whose
    /// exit code hid the failure of the next (review, 30 December 2026, U463).</summary>
    internal static RunRecord? OutcomeOf(RunKind kind, IEnumerable<RunRecord> history, DateTime startedUtc)
    {
        var saved = history.Where(r => r.Kind == kind && r.StartedUtc >= startedUtc.AddSeconds(-5) && r.EndedUtc is not null
            && r.Status != BackupRunStatus.Running && Guid.TryParseExact(r.Id, "N", out _)).OrderBy(r => r.StartedUtc).ToList();
        return saved.Count == 0 ? null : kind == RunKind.Check ? Combine(saved[0].BackupId, saved[0].BackupName, saved) : saved[0];
    }

    private static RunRecord Combine(string backupId, string backupName, IReadOnlyList<RunRecord> records)
    {
        if (records.Count == 1) return records[0];
        var now = DateTime.UtcNow;
        var decides = records.FirstOrDefault(r => r.Status == BackupRunStatus.Failed) ?? records.FirstOrDefault(r => r.Status != BackupRunStatus.Success) ?? records.LastOrDefault();
        return new RunRecord
        {
            Id = decides?.Id ?? Guid.NewGuid().ToString("N"),
            BackupId = backupId, BackupName = backupName, Kind = RunKind.Check,
            StartedUtc = records.Count > 0 ? records.Min(r => r.StartedUtc) : now,
            EndedUtc = records.Count > 0 ? records.Max(r => r.EndedUtc ?? now) : now,
            Status = records.Count == 0 ? BackupRunStatus.Skipped
                : records.Any(r => r.Status == BackupRunStatus.Failed) ? BackupRunStatus.Failed
                : records.All(r => r.Status == BackupRunStatus.Success) ? BackupRunStatus.Success
                : records.All(r => r.Status == BackupRunStatus.Skipped) ? BackupRunStatus.Skipped
                : BackupRunStatus.Warning,
            Summary = records.Count == 0 ? "No check ran." : string.Join("\n", records.Select(r => r.Summary)),
            Errors = records.SelectMany(r => r.Errors).ToList(),
            Warnings = records.SelectMany(r => r.Warnings).ToList(),
        };
    }

    private static string At(CellOutcome cell, IReadOnlyCollection<CellOutcome> done)
        => done.Select(Name).Distinct().Count() > 1 ? $" at «{Name(cell)}»" : "";

    /// <summary>The destination, with its storage name when it isn't the default.</summary>
    private static string Name(CellOutcome cell) => string.IsNullOrEmpty(cell.StorageName) || cell.StorageName == "default"
        ? cell.DestinationName : $"{cell.DestinationName} ({cell.StorageName})";

    private static string Reason(CellOutcome cell, string title)
    {
        var text = (cell.LastError ?? cell.Summary ?? "").Trim();
        // A restore check's result starts with its own name ("[source → destination] Restore
        // check (100% of files)"): when the headline already says it, start with what happened.
        var firstLine = text.Split('\n', 2);
        if (firstLine.Length == 2 && System.Text.RegularExpressions.Regex.Replace(firstLine[0], @"^\[[^\]]*\]\s*", "").Trim() == title)
            text = firstLine[1].Trim();
        if (text.Length == 0) return "see the log for details.";
        return text.EndsWith('.') ? text : text + ".";
    }

    private static string Names(IEnumerable<string> names) => string.Join(", ", names.Distinct().Select(n => "«" + n + "»"));
}
