using System;
using System.Globalization;
using System.Linq;
using Backspace.Localization;
using Backspace.Models;
using Backspace.Services;

namespace Backspace.ViewModels;

/// <summary>
/// What a card says in one row of the list of backups (U445): the same facts
/// as the card, in the few words a column has room for. The reason, the
/// counts and the sizes are on hover and in the card the row opens.
/// </summary>
public sealed partial class BackupCardViewModel
{
    private BackupCheckState? _checkState;

    private string Ago(DateTime utc) => Tr.Shown(HumanFormat.Ago(utc, UtcNow()));
    private static string Capital(string text)
        => text.Length > 0 && char.IsLower(text[0]) ? char.ToUpper(text[0], CultureInfo.CurrentUICulture) + text[1..] : text;
    private static string Percent(string key, double percent) => Tr.Format(key, Math.Floor(percent).ToString("0", CultureInfo.CurrentCulture));

    /// <summary>"2h ago"; a word before it for anything but a good backup:
    /// "Failed · 1h ago", "Running · 43%".</summary>
    internal string RowLastRun
    {
        get
        {
            if (ShowsRunInLastBackup)
                return IsQueued ? Tr.Get("Code_BackupCard_Queued3")
                    : OverallPercent >= 1 ? Percent("Code_BackupList_RunningPercent", OverallPercent) : Tr.Get("Code_BackupCard_Running");
            // Something the card says instead of its last run: a destination
            // that needs its password, a stop being asked for.
            if (LastRunLabel != _lastRunAgeLabel) return LastRunLabel;
            if (_stoppedByYouAt is { } stopped) return Tr.Format("Code_BackupList_Stopped", Ago(stopped));
            if (_historyUnread) return UnreadLabel;
            if (_lastRun is not { } last) return _quiet is null && !_neverBackedUp ? Tr.Get("Code_BackupCard_NeverRun") : Tr.Get("Code_BackupCard_NotBackedUpYet");
            if (_neverBackedUp) return Tr.Get("Code_BackupCard_NotBackedUpYet");
            var ago = Ago(last.When);
            return last.Status switch
            {
                BackupRunStatus.Failed => Tr.Format("Code_BackupList_Failed", ago),
                BackupRunStatus.Skipped => Tr.Format("Code_BackupList_Skipped", ago),
                BackupRunStatus.Warning => Tr.Format("Code_BackupList_Warnings", ago),
                _ when _missed => Tr.Format("Code_BackupList_Overdue", ago),
                _ => Capital(ago),
            };
        }
    }

    internal string RowLastRunTooltip => ShowsRunInLastBackup && !IsQueued ? ProgressTooltip : LastRunDetail;

    /// <summary>"Checked 3h ago", "Not checked yet", "Checking · 43%".</summary>
    internal string RowHealth
    {
        get
        {
            if (ShowsHealthActivity)
                return IsQueued ? Tr.Get("Code_BackupCard_Queued3")
                    : CheckProgressKnown && CheckPercent >= 1 ? Percent("Code_BackupList_CheckingPercent", CheckPercent) : Tr.Get("Code_BackupCard_Checking");
            if (_checkState is not { } state || VerifyClass == "loading" || _checkHistoryReadFailed && !_checkHistoryLoaded) return VerifyLabel;
            return state.Standing switch
            {
                CheckStanding.None => Tr.Get("Code_BackupList_NoChecks"),
                CheckStanding.Passed when state.StandingUtc is { } at => Tr.Format("Code_BackupList_Checked", Ago(at)),
                CheckStanding.Failed when state.StandingUtc is { } at => Tr.Format("Code_BackupList_Failed", Ago(at)),
                CheckStanding.Incomplete when state.StandingUtc is { } at => Tr.Format("Code_BackupList_Incomplete", Ago(at)),
                CheckStanding.Overdue => Tr.Get("Code_BackupList_CheckOverdue"),
                _ => Tr.Get("Code_BackupList_NotChecked"),
            };
        }
    }

    internal string RowHealthTooltip => ShowsHealthActivity ? CheckTooltip : VerifyLabel + (VerifyDetails.Length > 0 && VerifyDetails != VerifyLabel ? "\n\n" + VerifyDetails : "");

    /// <summary>When it runs next and how often: "Tonight 20:00" and "Daily".</summary>
    internal (string When, string Period, DateTime? At) RowNextRun
        => ComputerClaim.RestoreOnly ? (Tr.Get("Code_BackupList_RestoresOnly"), "", null)
            : !Snapshot.Enabled ? (Tr.Get("Code_BackupList_ManualOnly"), "", null)
            : Snapshot.Schedule.NextRunParts(DateTime.Now);

    /// <summary>When its last run ended, for sorting; now while it runs.</summary>
    internal DateTime RowLastRunAt => ShowsRunInLastBackup ? DateTime.MaxValue : _stoppedByYouAt ?? _lastRun?.When ?? DateTime.MinValue;
    /// <summary>When its checks last passed or failed, for sorting.</summary>
    internal DateTime RowHealthAt => _checkState?.StandingUtc ?? DateTime.MinValue;

    /// <summary>Which count of the list it is in: one only, what its row says first.</summary>
    internal BackupGroup RowGroup
    {
        get
        {
            if (IsRunning || ShowsTestRestore) return BackupGroup.Running;
            // As the notice above the cards judges it (U258), this backup alone.
            var health = BackupHealthSummary.Compute([Snapshot], _ => Health, UtcNow());
            return health.Affected.FirstOrDefault()?.Tone switch
            {
                "fail" => BackupGroup.Failed,
                "warn" or "skipped" => BackupGroup.Attention,
                "idle" => BackupGroup.NotRunYet,
                _ => health.Class == "ok" ? BackupGroup.Healthy : BackupGroup.All,
            };
        }
    }
}
