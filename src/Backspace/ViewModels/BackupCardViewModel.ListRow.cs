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

    /// <summary>Its last destination was removed: it can't run until it gets one.</summary>
    internal bool HasNoDestination => Snapshot.Targets.Count == 0;

    private string? _setupNeeded;
    /// <summary>One of its destinations was not ready when you ran it (U082).
    /// It says so until the destination is, also once the settings are read again.</summary>
    internal void NeedsSetup(string what) { _setupNeeded = what; ApplyStoredRunState(Snapshot); }
    internal void IsSetUp()
    {
        _setupNeeded = null;
        ApplyStoredRunState(Snapshot);
    }
    internal bool WasNotSetUp => _setupNeeded is not null;
    internal bool IsSetupNeeded => _setupNeeded is not null && !IsRunning;

    /// <summary>What it says of its last backup or its checks will change in a
    /// moment: its saved history is being read.</summary>
    internal bool RowIsReading => VerifyClass == "loading" || _historyUnread && !_checkHistoryReadFailed;

    /// <summary>"2h ago"; a word before it for anything but a good backup:
    /// "Failed · 1h ago", "Running · 43%".</summary>
    internal string RowLastRun
    {
        get
        {
            if (ShowsRunInLastBackup)
                return IsQueued ? Tr.Get("Code_BackupCard_Queued3")
                    : OverallPercent >= 1 ? Percent("Code_BackupList_RunningPercent", OverallPercent) : Tr.Get("Code_BackupCard_Running");
            if (IsSetupNeeded) return Tr.Get("Code_BackupList_NeedsSetup");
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
                _ when IsMissed => Tr.Format("Code_BackupList_Overdue", ago),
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

    /// <summary>The same under the title Health: a check that passed is its
    /// green tick and its age, "3h ago" (U447).</summary>
    internal string RowHealthShort => !ShowsHealthActivity && VerifyClass != "loading" && _checkState is { Standing: CheckStanding.Passed, StandingUtc: { } at } && !(_checkHistoryReadFailed && !_checkHistoryLoaded)
        ? Capital(Ago(at)) : RowHealth;

    /// <summary>How its last backup ended, for the filter, also while it runs
    /// again; empty while that isn't known.</summary>
    internal string RowResult => WasNotSetUp ? "setup" : _stoppedByYouAt is not null ? "stopped" : _historyUnread ? "" : _lastRun is not { } last || _neverBackedUp ? "never" : last.Status switch
    {
        BackupRunStatus.Failed => "fail",
        BackupRunStatus.Skipped => "skipped",
        BackupRunStatus.Warning => "warn",
        _ => IsMissed ? "missed" : "ok",
    };
    /// <summary>When that was.</summary>
    internal DateTime RowLastEndedAt => _stoppedByYouAt ?? _lastRun?.When ?? DateTime.MinValue;

    /// <summary>What its checks say, for the filter.</summary>
    internal string RowCheckResult => VerifyClass == "loading" || _checkState is not { } state ? "" : state.Standing switch
    {
        CheckStanding.None => "none",
        CheckStanding.Passed => "ok",
        CheckStanding.Failed => "fail",
        CheckStanding.Incomplete => "incomplete",
        CheckStanding.Overdue => "overdue",
        _ => "never",
    };

    internal bool RowHasNoChecks => !ShowsHealthActivity && VerifyClass != "loading" && _checkState is { Standing: CheckStanding.None };

    /// <summary>"Check failed · 23h ago": what a row without a health column
    /// says instead of a good last backup. Null when there is nothing to say.</summary>
    internal (string Text, bool Failed)? RowCheckAlert => ShowsHealthActivity || _checkState is not { } state ? null : (VerifyClass, state.Standing, state.StandingUtc) switch
    {
        ("fail", CheckStanding.Failed, { } at) => (Tr.Format("Code_BackupList_CheckFailed", Ago(at)), true),
        ("stale", CheckStanding.Incomplete, { } at) => (Tr.Format("Code_BackupList_CheckIncomplete", Ago(at)), false),
        ("stale", CheckStanding.Overdue, _) => (Tr.Get("Code_BackupList_CheckOverdue"), false),
        ("fail", _, _) => (VerifyLabel, true),
        ("stale", _, _) => (VerifyLabel, false),
        _ => null,
    };

    internal string RowHealthTooltip => ShowsHealthActivity ? CheckTooltip : VerifyLabel + (VerifyDetails.Length > 0 && VerifyDetails != VerifyLabel ? "\n\n" + VerifyDetails : "");

    /// <summary>When it runs next and how often: "Tonight 20:00" and "Daily".</summary>
    internal (string When, string Period, DateTime? At) RowNextRun
    {
        get
        {
            if (ComputerClaim.RestoreOnly) return (Tr.Get("Code_BackupList_RestoresOnly"), "", null);
            if (HasNoDestination) return ("–", "", null); // its schedule passes it by
            if (!Snapshot.Enabled) return (Tr.Get("Code_BackupList_ManualOnly"), "", null);
            var next = Snapshot.Schedule.NextRunParts(DateTime.Now);
            return (Capital(next.When), next.Period, next.At);
        }
    }

    /// <summary>When its last run ended, for sorting; now while it runs.</summary>
    internal DateTime RowLastRunAt => ShowsRunInLastBackup ? DateTime.MaxValue : _stoppedByYouAt ?? _lastRun?.When ?? DateTime.MinValue;
    /// <summary>When its checks last passed or failed, for sorting.</summary>
    internal DateTime RowHealthAt => _checkState?.StandingUtc ?? DateTime.MinValue;

    /// <summary>How the notice above the cards would judge it (U258), alone:
    /// a run going on leaves its last result standing until it ends (U379).</summary>
    internal BackupGroup RowGroup
    {
        get
        {
            var health = BackupHealthSummary.Compute([Snapshot], _ => Health, UtcNow());
            return health.Affected.FirstOrDefault()?.Tone switch
            {
                "fail" => BackupGroup.Failed,
                _ when IsSetupNeeded => BackupGroup.Attention,
                "warn" or "skipped" => BackupGroup.Attention,
                "idle" => BackupGroup.NotRunYet,
                _ => health.Class == "ok" ? BackupGroup.Healthy : BackupGroup.All,
            };
        }
    }
}
