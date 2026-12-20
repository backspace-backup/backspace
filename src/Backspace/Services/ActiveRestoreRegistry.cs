using System;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Backspace.Models;

namespace Backspace.Services;

/// <summary>Restore sessions remain inspectable until explicitly dismissed.
/// A separate concurrent map tracks operation ownership even before dispatcher
/// updates arrive, so quit and maintenance never mistake UI latency for idleness.</summary>
public sealed class ActiveRestoreRegistry
{
    private readonly ConcurrentDictionary<string, ActiveRestoreSession> _running = new();
    public ObservableCollection<ActiveRestoreSession> Sessions { get; } = new();
    public event Action? Changed;
    public event Action<ActiveRestoreSession>? SessionOpened;
    public bool HasAny => Sessions.Count > 0;
    public bool HasRunning => !_running.IsEmpty;
    /// <summary>The sessions running now (diagnostics).</summary>
    internal System.Collections.Generic.IReadOnlyList<ActiveRestoreSession> RunningSessions => _running.Values.ToList();
    /// <summary>A restore of files is running: test restores show on their
    /// backup's card, not in Restores (U205).</summary>
    public bool HasRunningFileRestores => _running.Values.Any(s => !s.IsTestRestore);

    public ActiveRestoreSession BeginTest(Backup backup, string label, DateTime startedUtc, Action? cancel, RestoreControl? control = null)
    {
        var session = new ActiveRestoreSession { Id = Guid.NewGuid().ToString("N"), BackupId = backup.Id,
            BackupName = backup.Name, DestinationName = "All backup destinations", TargetPath = "Temporary copies only · your original files are unchanged",
            SourcePath = label, StartedUtc = startedUtc, IsRunning = true, IsTestRestore = true, CancelAction = cancel };
        AttachControl(session, control);
        _running[session.Id] = session;
        // Not listed in Restores (U205, owner, 12 November 2026: "go ahead"):
        // it shows on its backup's card while it runs, and its result in Activity.
        MarshalToUi(() => Changed?.Invoke());
        return session;
    }

    /// <summary>The test restore running for this backup, if any (U198).</summary>
    public ActiveRestoreSession? RunningTestFor(string backupId)
        => _running.Values.FirstOrDefault(s => s.BackupId == backupId && s.IsTestRestore && s.IsRunning);

    public void Describe(ActiveRestoreSession session, string detail) => MarshalToUi(() => { session.Detail = detail; session.RaiseChanged(); });

    public ActiveRestoreSession Begin(Backup backup, RestoreRequest request, Action? cancel = null, RestoreControl? control = null)
    {
        var session = new ActiveRestoreSession
        {
            Id = Guid.NewGuid().ToString("N"), BackupId = backup.Id, BackupName = backup.Name,
            DestinationName = request.Destination.Name, TargetPath = request.TargetPath,
            SourcePath = request.SourcePath, Revision = request.Revision,
            TotalFiles = request.Files.Count, StartedUtc = DateTime.UtcNow,
            IsRunning = true, Owner = request.SessionOwner, CancelAction = cancel,
        };
        AttachControl(session, control);
        _running[session.Id] = session;
        MarshalToUi(() => { Sessions.Add(session); Changed?.Invoke(); });
        return session;
    }

    /// <param name="downloaded">Read from the destination so far by the current
    /// restic run, of <paramref name="downloadTotal"/> (restic patch 0006, U357; 0
    /// when restic does not say).</param>
    /// <param name="progressBytes">How far the restore has come, when it is more
    /// than <paramref name="bytesRestored"/> (<see cref="RestoreProgressMath"/>).</param>
    public void UpdateProgress(ActiveRestoreSession session, int totalFiles,
        int filesRestored, long totalBytes, long bytesRestored,
        long downloaded = 0, long downloadTotal = 0, long? progressBytes = null) => MarshalToUi(() =>
    {
        // Without an app (the service) this runs on the caller's thread: a
        // check's restic run and its comparison report at once (U373).
        lock (session) UpdateProgressCore(session, totalFiles, filesRestored, totalBytes, bytesRestored, downloaded, downloadTotal, progressBytes);
        session.RaiseChanged();
    });

    private static void UpdateProgressCore(ActiveRestoreSession session, int totalFiles,
        int filesRestored, long totalBytes, long bytesRestored, long downloaded, long downloadTotal, long? progressBytes)
    {
        session.TotalFiles = Math.Max(session.TotalFiles, totalFiles);
        session.RestoredCount = filesRestored;
        var sameTotal = session.TotalBytes == totalBytes;
        session.TotalBytes = totalBytes;
        session.BytesRestored = bytesRestored;
        // Never backwards: after Pause and Resume restic counts its download from 0 again.
        var progressed = progressBytes ?? RestoreProgressMath.Blend(bytesRestored, totalBytes, downloaded, downloadTotal);
        session.ProgressBytes = sameTotal && progressBytes != 0 ? Math.Max(session.ProgressBytes, progressed) : progressed;
        session.RecordDownload(downloaded, downloadTotal);
        session.RecordWork();
    }

    /// <summary>Names the temporary folder the restore writes into, or clears
    /// it once the engine has finished with it (U154).</summary>
    public void SetStagingPath(ActiveRestoreSession session, string? path) => MarshalToUi(() =>
    {
        if (path is not null && !session.IsRunning) return;
        session.StagingPath = path;
        session.RaiseChanged();
    });

    public void End(ActiveRestoreSession session, RestoreTerminalStatus status, string? errorMessage)
    {
        // A restore ends once (U431): its transfer finishing and its control
        // completing can both get here, on different threads, and the second
        // replaced the first's result.
        if (!session.TryEnd())
        {
            AppLogger.For<ActiveRestoreRegistry>().Warning("The restore {Id} of {Backup} already ended ({Status}); a second end ({Next}) is not applied",
                session.Id, session.BackupName, session.Status, status);
            return;
        }
        if (session.Control is not null && session.ControlChanged is not null)
            session.Control.Changed -= session.ControlChanged;
        _running.TryRemove(session.Id, out _);
        // Set before the end is signalled: a scheduled check reads it on its
        // own thread as soon as the session ends (Stop must count as stopped,
        // U242), before the UI's queue has run.
        session.Status = status;
        session.ErrorMessage = errorMessage;
        MarshalToUi(() =>
        {
            session.StagingPath = null;
            session.IsRunning = false;
            session.CancelAction = null;
            session.RaiseChanged();
            Changed?.Invoke();
        });
        session.CompletionSource.TrySetResult();
    }

    internal void FinishTransfer(ActiveRestoreSession session, RestoreTerminalStatus status, string? errorMessage)
    {
        if (session.Control is null) { End(session, status, errorMessage); return; }
        if (session.Phase == RestoreSessionPhase.Ended) return;
        session.TransferStatus = status;
        session.TransferError = errorMessage;
        session.TransferFinished = true;
        if (session.Control.State == RestoreControlState.Complete) FinishControlledSession(session);
        else MarshalToUi(session.RaiseChanged);
    }

    private void FinishControlledSession(ActiveRestoreSession session)
    {
        var control = session.Control!;
        var status = control.CompletionError is not null || control.RollbackRequired
            ? RestoreTerminalStatus.Error : control.WasCancelled ? RestoreTerminalStatus.Cancelled : session.TransferStatus;
        var error = control.CompletionError ?? (control.WasCancelled
            ? "Restore cancelled. Files copied by this attempt were removed; existing originals were preserved."
            : control.RollbackRequired ? "Restore could not finish. This attempt's output was removed; open the restore results for details."
            : session.TransferError);
        if (control.WasCancelled || control.RollbackRequired)
            UpdateProgress(session, session.TotalFiles, 0, session.TotalBytes, 0, progressBytes: 0);
        End(session, status, error);
    }

    public void Open(ActiveRestoreSession session) => MarshalToUi(() => SessionOpened?.Invoke(session));
    public void Dismiss(ActiveRestoreSession session) => _ = DismissAsync(session);
    public Task DismissAsync(ActiveRestoreSession session)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        MarshalToUi(async () =>
        {
            if (session.IsRunning || session.IsDismissing) { done.SetResult(); return; }
            session.IsDismissing = true;
            try
            {
                if (session.DismissAction is { } dismiss) await Task.Run(dismiss);
                if (Sessions.Remove(session)) Changed?.Invoke();
            }
            catch (OperationCanceledException) { /* Keep the result visible. */ }
            catch (Exception ex) { session.ErrorMessage = "Could not hide this result: " + ex.Message; session.RaiseChanged(); }
            finally { session.IsDismissing = false; done.SetResult(); }
        });
        return done.Task;
    }
    public void CancelAll()
    {
        foreach (var session in _running.Values) session.Cancel();
    }
    public Task WaitForCompletionAsync() => Task.WhenAll(_running.Values.Select(s => s.Completion));
    private void AttachControl(ActiveRestoreSession session, RestoreControl? control)
    {
        session.Control = control;
        if (control is null) return;
        session.ControlChanged = () =>
        {
            if (session.TransferFinished && control.State == RestoreControlState.Complete) FinishControlledSession(session);
            else MarshalToUi(session.RaiseChanged);
        };
        control.Changed += session.ControlChanged;
    }
    /// <summary>On the app's UI thread; at once where there is no app (the
    /// background service's worker, U234): a post there waited for a UI loop
    /// that never runs, so a restore check's progress stayed at "Preparing
    /// the files to restore" while it restored thousands of files.</summary>
    private static void MarshalToUi(Action action)
    {
        if (RunsWithoutUi() || Dispatcher.UIThread.CheckAccess()) action(); else Dispatcher.UIThread.Post(action);
    }

    internal static Func<bool> RunsWithoutUi = () => Avalonia.Application.Current is null;
}

public sealed class ActiveRestoreSession : INotifyPropertyChanged
{
    public required string Id { get; init; }
    public required string BackupId { get; init; }
    public required string BackupName { get; init; }
    public required string DestinationName { get; init; }
    public required string TargetPath { get; init; }
    public string SourcePath { get; init; } = "";
    public int Revision { get; init; }
    public object? Owner { get; init; }
    public int TotalFiles { get; set; }
    public int RestoredCount { get; set; }
    public long TotalBytes { get; set; }
    public long BytesRestored { get; set; }
    public DateTime StartedUtc { get; init; }
    public bool IsRunning { get; set; }
    public bool IsTestRestore { get; init; }
    internal VerifyOutcome? VerificationOutcome { get; set; }
    internal string? VerificationError { get; set; }
    public bool IsCancelling { get; private set; }
    public string Detail { get; set; } = "";
    public string OperationLabel => IsTestRestore ? "TEST RESTORE" : "FILE RESTORE";
    internal RestoreControl? Control { get; set; }
    internal Action? ControlChanged { get; set; }
    internal bool TransferFinished { get; set; }
    private int _ended;

    /// <summary>Where the restore is (U431): running, its files written while
    /// its output is completed or removed, or ended. It ends once.</summary>
    public RestoreSessionPhase Phase => Volatile.Read(ref _ended) == 1 ? RestoreSessionPhase.Ended
        : TransferFinished ? RestoreSessionPhase.Finishing : RestoreSessionPhase.Running;

    /// <summary>Ends it, once: false when it had already ended.</summary>
    internal bool TryEnd() => Interlocked.CompareExchange(ref _ended, 1, 0) == 0;
    internal RestoreTerminalStatus TransferStatus { get; set; }
    internal string? TransferError { get; set; }
    public bool IsPaused => Control?.State == RestoreControlState.Paused && IsRunning;
    public bool IsPausing => Control?.State == RestoreControlState.Pausing && IsRunning;
    public bool HasPauseControl => Control is not null && IsRunning;
    private bool _changingPause;
    internal bool IsDismissing { get; set; }
    public bool CanTogglePause => IsRunning && !IsCancelling && !_changingPause && Control?.State is RestoreControlState.Running or RestoreControlState.Paused;
    public string PauseLabel => IsPaused ? "Resume" : IsPausing ? "Pausing…" : "Pause";
    public string CancelLabel => IsCancelling ? "Cancelling…" : "Cancel";
    public bool CanCancel => IsRunning && !IsCancelling;
    public string TargetLabel => IsTestRestore ? TargetPath : $"Restoring into {TargetPath}";
    /// <summary>Temporary folder inside the target where restored files
    /// arrive until the restore finishes. Null before it exists and after
    /// the engine has finished with it (U154).</summary>
    public string? StagingPath { get; set; }
    public bool HasStagingFolder => IsRunning && !IsTestRestore && !string.IsNullOrEmpty(StagingPath);
    public void OpenStagingFolder()
    {
        if (HasStagingFolder) FolderLauncher.Open(StagingPath!);
    }
    public RestoreTerminalStatus Status { get; set; }
    public string? ErrorMessage { get; set; }
    internal Action? CancelAction { get; set; }
    internal Action? DismissAction { get; set; }
    internal TaskCompletionSource CompletionSource { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Completion => CompletionSource.Task;
    public bool IsComplete => !IsRunning;
    public string OpenActionLabel => IsRunning ? "View progress →" : "View results →";
    /// <summary>Restic knows what to restore but hasn't written anything yet:
    /// it downloads whole blocks of the backup (packs, up to 16 MiB, several
    /// at once) before writing any file from them, and counts only what it
    /// wrote. On a slow or limited connection that is most of a small restore,
    /// so it shows as downloading rather than 0% (U357).</summary>
    public bool IsDownloadingFirstData => IsRunning && !IsPaused && !TransferFinished && TotalBytes > 0 && BytesRestored == 0 && RestoredCount == 0;
    /// <summary>Read from the destination so far by the current restic run,
    /// and in all (restic patch 0006, U357). 0 until restic first says.</summary>
    public long BytesDownloaded { get; private set; }
    public long DownloadTotal { get; private set; }
    /// <summary>Bytes per second over the last few seconds; 0 until known.</summary>
    public double DownloadSpeed { get; private set; }
    /// <summary>How far the restore has come, in bytes of <see cref="TotalBytes"/>
    /// (<see cref="RestoreProgressMath"/>).</summary>
    public long ProgressBytes { get; set; }
    private readonly System.Collections.Generic.List<(long Tick, long Bytes)> _downloadSamples = new();
    internal void RecordDownload(long downloaded, long total, long? nowTick = null)
    {
        var now = nowTick ?? Environment.TickCount64;
        // A new restic run (the next destination, or after Resume) counts from 0 again.
        if (downloaded < BytesDownloaded || total != DownloadTotal) { _downloadSamples.Clear(); DownloadSpeed = 0; }
        BytesDownloaded = Math.Max(0, downloaded); DownloadTotal = Math.Max(0, total);
        _downloadSamples.Add((now, BytesDownloaded));
        // The oldest sample kept is the last one at least 10 s old: the speed is over the last 10 s or more.
        while (_downloadSamples.Count > 1 && now - _downloadSamples[1].Tick >= 10_000) _downloadSamples.RemoveAt(0);
        var first = _downloadSamples[0];
        DownloadSpeed = now - first.Tick >= 2_000 ? (BytesDownloaded - first.Bytes) * 1000d / (now - first.Tick) : DownloadSpeed;
        if (DownloadTotal == 0) DownloadSpeed = 0;
    }
    /// <summary>How much of a check is done, between 0 and 1: its bytes and
    /// its files count half each. A batch of many small files takes about as
    /// long as one of a few large ones, so bytes alone left an 80,000-file
    /// check at 30% for an hour of small files (U373).</summary>
    internal double WorkDone => (TotalBytes > 0 ? Math.Clamp((double)Math.Max(BytesRestored, ProgressBytes) / TotalBytes, 0, 1) : 0) / 2
        + (TotalFiles > 0 ? Math.Clamp((double)RestoredCount / TotalFiles, 0, 1) : 0) / 2;
    private (long Tick, double Work)? _workStart;
    private TimeSpan? _checkTimeLeft;
    /// <summary>The time a check still needs, all of it: what is left at the
    /// pace since it started or resumed. Null until it has been measured for
    /// a minute. The time left of the restic run under way (one batch) said
    /// "about 9s left" through hours of checking (U373).</summary>
    public TimeSpan? CheckTimeLeft => IsTestRestore && IsRunning && !IsPaused ? _checkTimeLeft : null;
    internal void RecordWork(long? nowTick = null)
    {
        var now = nowTick ?? Environment.TickCount64;
        // A pause stops the clock: the pace restarts from the resume.
        if (!IsTestRestore || IsPaused || IsPausing || TotalFiles == 0) { _workStart = null; _checkTimeLeft = null; return; }
        var work = WorkDone;
        if (_workStart is not { } start || work < start.Work) { _workStart = (now, work); _checkTimeLeft = null; return; }
        var seconds = (now - start.Tick) / 1000d;
        var gained = work - start.Work;
        _checkTimeLeft = seconds >= 60 && gained > 0 ? TimeSpan.FromSeconds(Math.Min((1 - work) * seconds / gained, TimeSpan.FromDays(365).TotalSeconds)) : null;
    }
    /// <summary>A check's step while it recovers and compares files.</summary>
    public string CheckingLabel => $"Restoring and comparing files · {RestoredCount:N0} of {TotalFiles:N0} files"
        + (CheckTimeLeft is { } left ? " · " + BackupLiveProgress.TimeLeft(left) : "");
    /// <summary>restic is still reading the backup from the destination: with
    /// its counts until all has arrived, without them until the first bytes
    /// are written.</summary>
    public bool IsDownloading => IsRunning && !IsPaused && !TransferFinished
        && (DownloadTotal > 0 ? BytesDownloaded < DownloadTotal : IsDownloadingFirstData);
    /// <summary>A check names no destination here: its card already shows
    /// where it reads from, and its session spans every destination.
    /// "Downloading from Google Drive · 120 MB of 400 MB · 2.1 MB/s · about 2m left".
    /// A check downloads one batch at a time: its time left is the whole
    /// check's (<see cref="CheckTimeLeft"/>), never the batch's (U373).</summary>
    public string DownloadingLabel => IsTestRestore
        ? (DownloadTotal <= 0 ? "Downloading the files to check…"
            : $"Downloading the files to check · {HumanFormat.Size(Math.Min(BytesDownloaded, DownloadTotal))} of {HumanFormat.Size(DownloadTotal)}"
              + (DownloadSpeed > 0 ? $" · {HumanFormat.Size((long)DownloadSpeed)}/s" : ""))
            + (CheckTimeLeft is { } left ? " · " + BackupLiveProgress.TimeLeft(left) : "")
        : DownloadTotal <= 0 ? $"Downloading from {DestinationName}…"
        : $"Downloading from {DestinationName}"
            + $" · {HumanFormat.Size(Math.Min(BytesDownloaded, DownloadTotal))} of {HumanFormat.Size(DownloadTotal)}"
            + (DownloadSpeed > 0 ? $" · {HumanFormat.Size((long)DownloadSpeed)}/s · " + BackupLiveProgress.TimeLeft(TimeSpan.FromSeconds(Math.Max(0, DownloadTotal - BytesDownloaded) / DownloadSpeed)) : "");
    public bool IsProgressIndeterminate => IsRunning && !IsPaused && ((TotalBytes == 0 && RestoredCount == 0) || (IsDownloadingFirstData && DownloadTotal <= 0));
    public double PercentComplete => TotalBytes > 0 ? Math.Clamp((double)Math.Max(BytesRestored, ProgressBytes) / TotalBytes, 0, 1)
        : TotalFiles == 0 ? 0 : Math.Clamp((double)RestoredCount / TotalFiles, 0, 1);
    public string ProgressLabel => IsTestRestore ? $"{RestoredCount:N0} of {TotalFiles:N0} files checked · {BytesRestored / 1048576d:N1} / {TotalBytes / 1048576d:N1} MiB" : TotalFiles == 0 ? (IsRunning ? "Preparing restore…" : $"{RestoredCount} files recovered") : IsDownloadingFirstData
        ? $"{TotalFiles:N0} files to restore · they appear as each part of the backup arrives"
        : IsProgressIndeterminate
        ? $"Restoring {TotalFiles} files · final counts pending" : $"{RestoredCount} of {TotalFiles} files";
    public string StatusLabel => IsCancelling && IsRunning ? "Cancelling…" : IsPaused ? "Paused" : IsPausing ? "Pausing…" : TransferFinished && IsRunning ? "Finishing restore…" : IsDownloading ? DownloadingLabel : IsProgressIndeterminate ? (IsTestRestore ? "Preparing check…" : "Restoring…") : IsRunning ? $"{(IsTestRestore ? "Checking" : "Restoring")} {(int)(PercentComplete * 100)}%" : Status switch
    {
        RestoreTerminalStatus.Success => "Done",
        RestoreTerminalStatus.Warning => "Done with warnings",
        RestoreTerminalStatus.Error => "Failed",
        RestoreTerminalStatus.Cancelled => "Cancelled",
        _ => Status.ToString(),
    };
    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? Changed;
    public void RaiseChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        Changed?.Invoke();
    }
    /// <summary>Cancel pressed by you: a restore check stopped this way is
    /// not a result (U242).</summary>
    public void CancelByYou()
    {
        if (!CanCancel) return;
        StopsByYou.Mark(BackupId);
        Cancel();
    }
    public void Cancel()
    {
        if (!CanCancel) return;
        IsCancelling = true; RaiseChanged();
        try { CancelAction?.Invoke(); }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { ErrorMessage = "Could not save cancellation: " + ex.Message; IsCancelling = false; RaiseChanged(); }
    }
    public async void TogglePause() => await TogglePauseAsync();
    public async Task TogglePauseAsync()
    {
        if (!CanTogglePause) return;
        var resume = IsPaused;
        _changingPause = true; RaiseChanged();
        try { await Task.Run(() => { if (resume) Control!.Resume(); else Control!.Pause(); }); }
        catch (OperationCanceledException) { /* The previous pause setting is retained. */ }
        catch (Exception ex) { ErrorMessage = "Could not change pause state: " + ex.Message; RaiseChanged(); }
        finally { _changingPause = false; RaiseChanged(); }
    }
}

/// <summary>Where a restore (of files, or a restore check's) is (U431,
/// restores in progress): see <see cref="ActiveRestoreSession.Phase"/>.</summary>
public enum RestoreSessionPhase
{
    /// <summary>Its files are being restored (it may be paused).</summary>
    Running,
    /// <summary>Its files are written; its output is being moved into place,
    /// or removed after a cancellation.</summary>
    Finishing,
    /// <summary>Ended with its result, once.</summary>
    Ended,
}
