using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Backspace.Services;

namespace Backspace.ViewModels;

/// <summary>Edit backup settings while the backup runs (U361, U362): the
/// settings are shown read-only, with why and how to change them, and the
/// window unlocks by itself once the run has really ended.</summary>
public sealed partial class BackupEditorViewModel
{
    private BackupEditSession? _session;
    private Func<Task>? _stopRun;
    private Avalonia.Threading.DispatcherTimer? _sessionTimer;

    /// <summary>The settings are shown, not changeable.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChange), nameof(CancelLabel))]
    private bool _isViewOnly;

    /// <summary>What stands in the way of changing the settings, and what to do.</summary>
    [ObservableProperty] private string _viewOnlyMessage = "";

    /// <summary>The run can be stopped from here (not while another window edits).</summary>
    [ObservableProperty] private bool _canStopRun;

    /// <summary>Stop was clicked; the run is ending.</summary>
    [ObservableProperty] private bool _stopping;

    /// <summary>Said while the settings are open and a run of the backup waits for them.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRunWaiting))]
    private string? _runWaitingMessage;

    /// <summary>Shown once the read-only window has unlocked.</summary>
    [ObservableProperty] private bool _unlockedAfterRun;

    public bool CanChange => !IsViewOnly;
    public bool HasRunWaiting => RunWaitingMessage is not null;
    public string CancelLabel => IsViewOnly ? "Close" : "Cancel";

    /// <summary>True when this editor holds the settings: Save may write them.</summary>
    internal bool HoldsSettings => _session is null || _session.Holds;

    internal const string RunningMessage = "This backup is running, so its settings are shown read-only. " +
        "Stop it to change them, or keep this window open: it unlocks by itself when the run ends.";
    internal const string ElsewhereMessage = "These settings are open for editing in another Backspace window. " +
        "Close them there to change them here; this window unlocks by itself.";

    /// <summary>Takes the backup's settings for editing, or shows them
    /// read-only until it can (U362).</summary>
    internal void AttachSession(BackupEditSession session, Func<Task>? stopRun)
    {
        _session = session;
        _stopRun = stopRun;
        EditBlock block;
        try { block = session.Holds ? EditBlock.None : session.TryTake(); }
        catch (Exception ex)
        {
            _log.Warning(ex, "Could not check whether {Backup} runs; its settings open read-only", Working.Name);
            block = EditBlock.Running;
        }
        Apply(block, first: true);
        _sessionTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _sessionTimer.Tick += (_, _) => Poll();
        _sessionTimer.Start();
    }

    /// <summary>One look at the hold: retried while read-only; while
    /// editing, whether a run waits for this window.</summary>
    internal void Poll()
    {
        if (_session is null) return;
        try
        {
            if (!_session.Holds) Apply(_session.TryTake(attempts: 1), first: false);
            else RunWaitingMessage = _session.RunWaiting
                ? $"«{Working.Name}» is due to run and waits until you save or close this window."
                : null;
        }
        catch (Exception ex) { _log.Warning(ex, "Could not check whether {Backup} runs", Working.Name); }
    }

    private void Apply(EditBlock block, bool first)
    {
        if (block == EditBlock.None)
        {
            if (IsViewOnly)
            {
                _log.Information("Edit backup settings for {Backup}: the run ended, the settings can change now", Working.Name);
                UnlockedAfterRun = true;
                const string viewing = "Settings of «";
                if (HeaderTitle.StartsWith(viewing, StringComparison.Ordinal)) HeaderTitle = "Edit «" + HeaderTitle[viewing.Length..];
            }
            IsViewOnly = false;
            CanStopRun = false;
            Stopping = false;
            ViewOnlyMessage = "";
            return;
        }
        if (first)
        {
            _log.Information("Edit backup settings for {Backup} opens read-only: {Reason}", Working.Name, block);
            // Every setting in view: Advanced can't be opened while read-only.
            IsAdvancedOpen = true;
        }
        IsViewOnly = true;
        CanStopRun = block == EditBlock.Running && _stopRun is not null && !Stopping;
        ViewOnlyMessage = block == EditBlock.Running
            ? (Stopping ? "Stopping the run… This window unlocks as soon as it has ended." : RunningMessage)
            : ElsewhereMessage;
    }

    [RelayCommand]
    private async Task StopRun()
    {
        if (_stopRun is null || Stopping) return;
        Stopping = true;
        CanStopRun = false;
        ViewOnlyMessage = "Stopping the run… This window unlocks as soon as it has ended.";
        try { await _stopRun(); }
        catch (Exception ex)
        {
            _log.Warning(ex, "Stopping {Backup} from its settings failed", Working.Name);
            Stopping = false;
            CanStopRun = true;
            ViewOnlyMessage = "The run could not be stopped: " + ex.Message;
        }
    }

    private void StopSessionTimer()
    {
        _sessionTimer?.Stop();
        _sessionTimer = null;
    }
}
