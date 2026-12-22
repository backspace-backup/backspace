using System;
using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia.Data.Converters;
using Backspace.Models;
using Backspace.Services;
using Backspace.Localization;

namespace Backspace.ViewModels;

/// <summary>
/// One entry of Activity &amp; logs' run picker (U232, owner, 12 November 2026:
/// "the Pick a run dropdown is unreadable, please completely revamp it so it
/// is pleasant to use, functional, stunning"). Each run reads as what it was
/// (Backup, Data check (1 GiB sample), Restore check, Cleanup), when ("Today
/// 14:38"), how it ended as a coloured pill with how long it took, and one
/// short line of detail; the whole summary is on hover. A row never wraps.
/// </summary>
public sealed record RunPickerRow(string Title, string When, string Outcome, string Detail, string Tooltip,
    bool IsOk, bool IsWarn, bool IsFail, bool IsRunning)
{
    public static readonly IValueConverter To = new FuncValueConverter<RunRecord?, RunPickerRow?>(r => r is null ? null : From(r));

    public bool HasDetail => Detail.Length > 0;

    private static readonly Regex CheckName = new(@"^(?:Structure check|Data check(?: \([^)]*\))?|Restore check(?: \([^)]*\))?|Sample test restore(?: \([^)]*\))?)",
        RegexOptions.CultureInvariant);
    private static readonly Regex Echo = new(@"^(?:[\s·:.,-]*)(?:passed|completed|finished|succeeded|done)\b[^·]*$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static RunPickerRow From(RunRecord r) => From(r, DateTime.Now);

    internal static RunPickerRow From(RunRecord r, DateTime now)
    {
        var running = r is { Status: BackupRunStatus.Running, EndedUtc: null };
        var summary = RunSummaryWording.ForDisplay(r.Summary, r.Status);
        var firstLine = summary.Split('\n', 2)[0].Trim();
        if (firstLine.StartsWith("Running: ", StringComparison.Ordinal)) firstLine = firstLine[9..];
        var title = TitleOf(r, firstLine);
        var took = r.EndedUtc is { } ended ? " · " + Tr.Shown(MaintenanceRunLog.Took(ended - r.StartedUtc)) : "";
        var outcome = running ? Tr.Get("Code_RunPicker_Running") : r.Status switch
        {
            BackupRunStatus.Success => (r.Kind switch
            {
                RunKind.Backup => Tr.Get("Code_RunPicker_Completed"),
                RunKind.Prune => Tr.Get("Code_RunPicker_Done"),
                RunKind.Restore => Tr.Get("Code_RunPicker_Restored"),
                _ => Tr.Get("Code_RunPicker_Passed"),
            }) + took,
            BackupRunStatus.Warning => Tr.Format("Code_RunPicker_NeedsAttention", took),
            BackupRunStatus.Failed => Tr.Format("Code_RunPicker_Failed", took),
            BackupRunStatus.Skipped => Tr.Format("Code_RunPicker_Skipped", took),
            _ => r.Status.ToString(),
        };
        // The detail adds to the title and the pill; it doesn't repeat them.
        var detail = firstLine;
        if (detail.StartsWith(title, StringComparison.OrdinalIgnoreCase)) detail = detail[title.Length..];
        detail = detail.TrimStart(' ', '·', ':', '.', ',', '-');
        if (Echo.IsMatch(detail) || running || string.Equals(detail, r.Status.ToString(), StringComparison.OrdinalIgnoreCase)) detail = "";
        // The pill has the duration already.
        detail = Regex.Replace(detail, @"\s*·\s*in \d+[hms][\w ]*$", "");
        if (detail.Length > 0) detail = char.ToUpper(detail[0], CultureInfo.InvariantCulture) + detail[1..];
        return new RunPickerRow(Tr.Shown(title), WhenLabel(r.StartedUtc.ToLocalTime(), now), outcome, Tr.Shown(detail),
            Tr.Shown(string.IsNullOrWhiteSpace(summary) ? title : summary),
            IsOk: !running && r.Status == BackupRunStatus.Success,
            IsWarn: !running && r.Status is BackupRunStatus.Warning or BackupRunStatus.Skipped,
            IsFail: !running && r.Status == BackupRunStatus.Failed,
            IsRunning: running);
    }

    private static string TitleOf(RunRecord r, string firstLine)
    {
        // The name in the summary gives the size ("Data check (1 GiB sample)"),
        // when it is the same kind of check as the record's.
        if (r.Kind is RunKind.Check or RunKind.TestRestore && CheckName.Match(firstLine) is { Success: true } named)
        {
            var name = named.Value.StartsWith("Sample test restore", StringComparison.Ordinal) ? "Restore check" + named.Value["Sample test restore".Length..] : named.Value;
            var family = r.Kind == RunKind.TestRestore ? CheckKind.TestRestore : r.CheckKind;
            var fits = family switch
            {
                null => true,
                CheckKind.Structure => name == "Structure check",
                CheckKind.DataSample => name.StartsWith("Data check (", StringComparison.Ordinal) && name != "Data check (all data)",
                CheckKind.FullDataRead => name == "Data check (all data)",
                CheckKind.TestRestore => name.StartsWith("Restore check", StringComparison.Ordinal),
                _ => false,
            };
            if (fits) return name;
        }
        return r.Kind switch
        {
            RunKind.Backup => "Backup",
            RunKind.Prune => "Cleanup",
            RunKind.Restore => "Restore",
            RunKind.TestRestore => "Restore check",
            RunKind.Check => r.CheckKind switch
            {
                CheckKind.Structure => "Structure check",
                CheckKind.DataSample => "Data check",
                CheckKind.FullDataRead => "Data check (all data)",
                CheckKind.TestRestore => "Restore check",
                _ => "Check",
            },
            _ => r.Kind.ToString(),
        };
    }

    /// <summary>"Today 14:38", "Yesterday 20:00", "Tue 14:38" this week, then "10 Nov 2026 14:38".</summary>
    internal static string WhenLabel(DateTime local, DateTime now, bool inSentence = false)
    {
        var time = local.ToString("HH:mm", CultureInfo.InvariantCulture);
        var days = (now.Date - local.Date).Days;
        // Day and month names in the window's language (English names in English).
        var names = Tr.NamesCulture;
        return days switch
        {
            0 => Tr.Format(inSentence ? "Code_RunPicker_TodayInSentence" : "Code_RunPicker_Today", time),
            1 => Tr.Format(inSentence ? "Code_RunPicker_YesterdayInSentence" : "Code_RunPicker_Yesterday", time),
            > 1 and < 7 => local.ToString("ddd ", names) + time,
            _ => local.ToString("d MMM yyyy ", names) + time,
        };
    }
}

/// <summary>
/// One entry of Activity &amp; logs' backup picker, styled like the run
/// picker (U232, owner: "Make sure the Backup selector dropdown dimension and
/// format is as well done as the run selector"): the backup's name with a dot
/// for how its last backup ended, and when that was.
/// </summary>
public sealed record BackupPickerRow(string Name, string Last, bool IsOk, bool IsWarn, bool IsFail, bool IsOff)
{
    public static readonly IValueConverter To = new FuncValueConverter<string?, BackupPickerRow?>(name => name is null ? null : From(name));

    public static BackupPickerRow From(string name) => From(name, ServiceLocator.Config.Current.Backups, DateTime.Now);

    internal static BackupPickerRow From(string name, System.Collections.Generic.IEnumerable<Backup> backups, DateTime now)
    {
        if (name == StorageCleaner.DestinationsBucketName)
            return new BackupPickerRow(Tr.Get("Code_RunPicker_RemovedDestinations"), Tr.Get("Code_RunPicker_ErasingADestinationsData"), false, false, false, true);
        var backup = System.Linq.Enumerable.FirstOrDefault(backups, b => b.Name == name);
        if (backup is null) return new BackupPickerRow(name, "", false, false, false, true);
        // The last run its card shows, from the run history (U285): the
        // window's settings hold no run results when the background service
        // runs the backups, and said "Not backed up yet" for every backup.
        var (status, end) = BackupCardViewModel.Shown.TryGetValue(backup.Id, out var shown)
            ? shown is { } s ? (s.Status, (DateTime?)s.EndUtc) : (BackupRunStatus.NeverRun, null)
            : (backup.LastRunStatus, backup.LastRunEndUtc);
        var last = end is { } at && status != BackupRunStatus.NeverRun
            ? Tr.Format("Code_RunPicker_LastBackup", RunPickerRow.WhenLabel(at.ToLocalTime(), now, inSentence: true), status switch
            {
                BackupRunStatus.Success => Tr.Get("Code_RunPicker_StatusCompleted"),
                BackupRunStatus.Warning => Tr.Get("Code_RunPicker_StatusNeedsAttention"),
                BackupRunStatus.Failed => Tr.Get("Code_RunPicker_StatusFailed"),
                BackupRunStatus.Skipped => Tr.Get("Code_RunPicker_StatusSkipped"),
                _ => Tr.Shown(status.ToString()).ToLowerInvariant(),
            })
            // Its card is still reading its history (U433).
            : BackupCardViewModel.Unread.ContainsKey(backup.Id) ? Tr.Get("Code_BackupCard_ReadingHistory")
            : Tr.Get("Code_RunPicker_NotBackedUpYet");
        if (!backup.Enabled) last += Tr.Get("Code_RunPicker_AutomaticBackupsOff");
        return new BackupPickerRow(name, last,
            IsOk: status == BackupRunStatus.Success, IsWarn: status is BackupRunStatus.Warning or BackupRunStatus.Skipped,
            IsFail: status == BackupRunStatus.Failed, IsOff: status == BackupRunStatus.NeverRun);
    }
}
