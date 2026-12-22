using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Backspace.Models;
using Backspace.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using Backspace.Localization;

namespace Backspace.ViewModels;

public sealed partial class BackupHistoryViewModel : ObservableObject
{
    private readonly Backup _backup;
    private IReadOnlyList<RunRecord> _runs;
    private Dictionary<string, RunRecord> _byId;
    public string Title => Tr.Format("Code_History_History", _backup.Name);
    public string Schedule => _backup.Enabled ? Tr.Format("Code_History_BackupSchedule", _backup.Schedule.DescribeNextRun(DateTime.Now)) : Tr.Get("Code_History_AutomaticBackupsAreOff");
    public string[] Filters { get; } = { "Backup runs", "Checks", "All activity" };
    [ObservableProperty] private string _selectedFilter;
    public ObservableCollection<BackupHistoryRow> Rows { get; } = new();
    public bool IsEmpty => Rows.Count == 0;
    public BackupHistoryViewModel(Backup backup, IReadOnlyList<RunRecord> runs, bool checks)
    { _backup = backup; _runs = runs; _byId = runs.GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.First()); _selectedFilter = checks ? "Checks" : "Backup runs"; Refresh(); }
    partial void OnSelectedFilterChanged(string value) => Refresh();
    public void UpdateRuns(IReadOnlyList<RunRecord> runs)
    {
        _runs = runs;
        _byId = runs.GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.First());
        Refresh();
    }
    private BackupHistoryRow? _live;

    /// <summary>What runs now (U216, owner: "It should already show it, not
    /// just completed work"): a row at the top leading to its live log;
    /// null when nothing runs.</summary>
    public void SetLive(string? title, string detail)
    {
        _live = title is null ? null : new BackupHistoryRow("", _backup.Id, DateTime.UtcNow, BackupRunStatus.Running, title, detail, false) { IsLive = true };
        Refresh();
    }

    private void Refresh()
    {
        var rows = new List<BackupHistoryRow>();
        if (_live is not null) rows.Add(_live);
        if (SelectedFilter == "Checks")
            foreach (var entry in BackupCheckHistory.Entries(_backup, _runs))
                rows.Add(new(entry.RunId, _backup.Id, entry.When, entry.Status, entry.Scope, entry.Summary,
                    _byId.GetValueOrDefault(entry.RunId) is { } checkRun && FactsOf(checkRun).HasLog));
        else
            // A restore check run as a check is one row: its check (U232).
            foreach (var run in LogsViewModel.WithoutFoldedRestoreRecords(_runs).Where(r => r.BackupId == _backup.Id && (SelectedFilter == "All activity" || r.Kind == RunKind.Backup)).OrderByDescending(r => r.StartedUtc))
                rows.Add(new(run.Id, _backup.Id, run.StartedUtc, run.Status,
                    run.Kind switch { RunKind.TestRestore => run.TriggeredAutomatically ? Tr.Get("Code_History_AutomaticRestoreCheck") : Tr.Get("Code_History_RestoreCheck"), RunKind.Check => run.CheckKind is { } check ? BackupCheck.Name(check) : Tr.Get("Code_History_RepositoryCheck"), RunKind.Prune => Tr.Get("Code_History_Cleanup"), _ => run.Kind.ToString() }, run.Summary,
                    FactsOf(run).HasLog) { Added = FactsOf(run).Added, CanShowChanges = run.Kind == RunKind.Backup && run.Status is BackupRunStatus.Success or BackupRunStatus.Warning });
        // The history is read again whenever it may have changed: the same
        // rows stay, so a button being clicked is not replaced under the
        // pointer (E53 on GitHub, 12 December 2026).
        if (rows.SequenceEqual(Rows)) return;
        Rows.Clear();
        foreach (var row in rows) Rows.Add(row);
        OnPropertyChanged(nameof(IsEmpty));
    }
    /// <summary>The backup and the run a row stands for, to show what it added (U143).</summary>
    internal (Backup Backup, RunRecord? Run) RunFor(string runId) => (_backup, _byId.GetValueOrDefault(runId));
    /// <summary>The runs shown, for What this backup added (U297).</summary>
    internal IReadOnlyList<RunRecord> Runs => _runs;

    /// <summary>"476 new · 157 changed · 1.6 GB added" for a backup (U142):
    /// recorded with the run, or read from its own log's recap for runs saved
    /// before the figures were recorded.</summary>
    internal static string Added(RunRecord run)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        // What the cleanup after it freed (U142, 6 November 2026), only when
        // it freed something: with what was added, it shows why the storage
        // doesn't only grow.
        var freed = run.BytesFreed > 0 ? Tr.Format("Code_History_Freed", BackupLiveProgress.Bytes(run.BytesFreed)) : "";
        if (run.Kind == RunKind.Prune && run.Status is (BackupRunStatus.Success or BackupRunStatus.Warning) && freed.Length > 0)
            return run.SnapshotsRemoved switch
            {
                0 => freed,
                1 => Tr.Format("Code_History_N1OldBackupRemoved", freed),
                var n => Tr.Format("Code_History_OldBackupsRemoved", n.ToString("N0", culture), freed),
            };
        if (run.Kind != RunKind.Backup || run.Status is not (BackupRunStatus.Success or BackupRunStatus.Warning)) return "";
        var stats = run.FilesNew + run.FilesModified > 0 || run.BytesUploaded > 0
            ? (run.FilesNew, run.FilesModified, run.BytesUploaded)
            : BackupLiveProgress.StatsFromLog(run.LogPath) ?? run.Cells.Select(c => BackupLiveProgress.StatsFromLog(c.LogPath)).FirstOrDefault(s => s is not null);
        if (stats is not { } s) return freed;
        // No file new or changed: what the storage received is the new
        // snapshot's own record of the folders (their dates), not files
        // (owner, 2 December 2026, U299: "if 0 new and 0 change then there
        // shouldn't be anything added").
        var added = s.Item1 + s.Item2 == 0
            ? Tr.Get("Code_History_NoFileChanged")
            : Tr.Format("Code_History_NewChangedAdded", s.Item1.ToString("N0", culture), s.Item2.ToString("N0", culture), BackupLiveProgress.Bytes(s.Item3));
        return freed.Length > 0 ? added + " · " + freed : added;
    }

    private static bool HasLog(RunRecord run)
        => System.IO.File.Exists(run.LogPath) || run.Cells.Any(c => System.IO.File.Exists(c.LogPath));

    // What only the disk knows about a run: once for each run that ended. A
    // year of runs, some of whose logs are read, was looked up again on the
    // window's thread at every change of the list (U438).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (bool HasLog, string Added)> _facts = new(StringComparer.Ordinal);
    private (bool HasLog, string Added) FactsOf(RunRecord run)
        => run.EndedUtc is null ? (HasLog(run), Added(run)) : _facts.GetOrAdd(run.Id, _ => (HasLog(run), Added(run)));

    /// <summary>Looks up what the list needs about these runs, off the
    /// window's thread, before <see cref="UpdateRuns"/> shows them.</summary>
    internal void Prepare(IReadOnlyList<RunRecord> runs) { foreach (var run in runs) FactsOf(run); }
}

public sealed record BackupHistoryRow(string RunId, string BackupId, DateTime When, BackupRunStatus Status, string Kind, string Summary, bool HasLog)
{
    /// <summary>What a backup added (U142), or empty.</summary>
    public string Added { get; init; } = "";
    /// <summary>A backup that made a snapshot: its added files can be shown (U143).</summary>
    public bool CanShowChanges { get; init; }
    /// <summary>The run going on now (U216).</summary>
    public bool IsLive { get; init; }
    public bool HasAdded => Added.Length > 0;
    public string Timestamp => IsLive ? Tr.Get("Code_History_Now") : When.ToLocalTime().ToString("ddd d MMM yyyy · HH:mm:ss", Tr.DatesCulture) + " · " + HumanFormat.Ago(When);
    public string Result => Status switch { BackupRunStatus.Running => Tr.Get("Code_History_Running"), BackupRunStatus.Success => Tr.Get("Code_History_Passed"), BackupRunStatus.Failed => Tr.Get("Code_History_Failed"), BackupRunStatus.Skipped => Tr.Get("Code_History_SkippedCancelled"), BackupRunStatus.Warning => Tr.Get("Code_History_NeedsAttention"), _ => Status.ToString() };
    public bool Failed => Status == BackupRunStatus.Failed;
    public bool Passed => Status == BackupRunStatus.Success;
}
