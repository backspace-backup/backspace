using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Services.WebDav;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Backspace.Localization;

namespace Backspace.ViewModels;

/// <summary>
/// Mount's first step (U162): which revisions should the drive show? The
/// latest of each source is ticked; the person may tick more, or all. Only
/// the ticked revisions' trees are read, all before the drive appears. The
/// owner, 7 November 2026: "it is unlikely people would need to check
/// multiple revisions in the same mount." Nothing is remembered beyond the
/// dialog.
/// </summary>
public sealed partial class MountRevisionPickerViewModel : ObservableObject
{
    private readonly Backup _backup;
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<RevisionSummary>>> _listRevisions;
    private readonly Func<DateTime> _now;

    public MountRevisionPickerViewModel(Backup backup,
        Func<string, CancellationToken, Task<IReadOnlyList<RevisionSummary>>> listRevisions,
        Func<DateTime>? now = null)
    {
        _backup = backup;
        _listRevisions = listRevisions;
        _now = now ?? (() => DateTime.Now);
    }

    public string Title => Tr.Format("Code_MountPicker_Mount", _backup.Name);

    public ObservableCollection<MountRevisionGroup> Groups { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMount))]
    [NotifyPropertyChangedFor(nameof(ShowList))]
    private bool _isLoading = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMount))]
    [NotifyPropertyChangedFor(nameof(ShowList))]
    private string? _error;

    /// <summary>Why the revisions can't be read, and what the button beside it does (U367).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ErrorAction))] private DestinationTrouble? _trouble;
    public string? ErrorAction => Trouble?.ActionLabel;
    [RelayCommand]
    private async Task FixErrorAsync()
    {
        if (Trouble is not { } trouble) return;
        if (trouble.Action != TroubleAction.TryAgain && MountSelection.FirstTarget(_backup) is { } target
            && await RestoreViewModel.OpenDestinationAsync(target.Destination, trouble.Reason) is null) return;
        await LoadAsync();
    }

    public bool ShowList => !IsLoading && Error is null;
    public bool HasSeveralSources => Groups.Count > 1;

    private IEnumerable<MountRevisionRow> Rows => Groups.SelectMany(g => g.Rows);
    public int SelectedCount => Rows.Count(r => r.IsSelected);
    public int RevisionCount => Rows.Count();
    public bool CanMount => !IsLoading && Error is null && SelectedCount > 0;
    public bool AllSelected => RevisionCount > 0 && SelectedCount == RevisionCount;
    public bool ShowSelectAll => RevisionCount > Groups.Count;

    public string MountLabel => SelectedCount <= Groups.Count(g => g.Rows.Any(r => r.IsSelected))
        ? Tr.Get("Code_MountPicker_Mount2") : Tr.Format("Code_MountPicker_MountRevisions", SelectedCount);
    public string SelectAllLabel => AllSelected ? Tr.Get("Code_MountPicker_LatestOnly") : Tr.Format("Code_MountPicker_SelectAll", RevisionCount);

    /// <summary>Said under the list: what the choice costs.</summary>
    public string Hint => SelectedCount == 0
        ? Tr.Get("Code_MountPicker_TickAtLeastOneRevision")
        : SeveralPerSource
            ? Tr.Format("Code_MountPicker_BeforeTheDriveOpensBackspace", SelectedCount)
            : Tr.Get("Code_MountPicker_BeforeTheDriveOpensBackspace2");

    private bool SeveralPerSource => Groups.Any(g => g.Rows.Count(r => r.IsSelected) > 1);

    /// <summary>Lists every source's revisions, newest first, and ticks the
    /// latest of each.</summary>
    public async Task LoadAsync(CancellationToken ct = default)
    {
        IsLoading = true;
        Error = null;
        Trouble = null;
        Groups.Clear();
        try
        {
            // Its drive missing, or no network: said at once, not after a wait.
            if (MountSelection.FirstTarget(_backup) is { } first && await Task.Run(() => DestinationTrouble.Known(first.Destination), ct) is { } away)
            {
                Error = away.Reason;
                Trouble = away;
                return;
            }
            var folders = BackupMountTreeProvider.BuildSourceFolderMap(_backup.SourcePaths)
                .ToDictionary(kv => kv.Value, kv => kv.Key, StringComparer.Ordinal);
            var lists = await Task.WhenAll(_backup.SourcePaths.Select(path => _listRevisions(path, ct))).ConfigureAwait(true);
            for (var i = 0; i < lists.Length; i++)
            {
                if (lists[i].Count == 0) continue;
                var path = _backup.SourcePaths[i];
                var rows = lists[i].OrderByDescending(r => r.CreatedUtc)
                    .Select((r, index) => new MountRevisionRow(r, index == 0, _now(), Changed) { IsSelected = index == 0 })
                    .ToList();
                Groups.Add(new MountRevisionGroup(folders.TryGetValue(path, out var folder) ? folder : path, path, rows,
                    ShowHeading: _backup.SourcePaths.Count > 1));
            }
            if (Groups.Count == 0) Error = Tr.Get("Code_MountPicker_NoSnapshotsYetRunA");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            AppLogger.For<MountRevisionPickerViewModel>().Warning(ex, "Listing revisions to mount failed for {Backup}", _backup.Name);
            string Otherwise(string text) => Tr.Format("Code_MountPicker_CouldntReadThisBackupsRevisions", text);
            var trouble = MountSelection.FirstTarget(_backup) is { } target
                ? await Task.Run(() => DestinationTrouble.Of(target.Destination, ex, Otherwise))
                : new DestinationTrouble(Otherwise(Tr.Shown(ex.Message)), TroubleAction.TryAgain, Away: false);
            Error = trouble.Reason;
            Trouble = trouble;
        }
        finally
        {
            IsLoading = false;
            Changed();
        }
    }

    /// <summary>Ticks every revision, or back to the latest of each source.</summary>
    [RelayCommand]
    private void ToggleAll()
    {
        var all = !AllSelected;
        // Counted once at the end, not again for each of a thousand revisions.
        _togglingAll = true;
        try
        {
            foreach (var group in Groups)
                for (var i = 0; i < group.Rows.Count; i++)
                    group.Rows[i].IsSelected = all || i == 0;
        }
        finally { _togglingAll = false; }
        Changed();
    }

    /// <summary>The ticked revisions, or null when none are.</summary>
    public MountSelection? ToSelection()
    {
        if (!CanMount) return null;
        return new MountSelection(Groups
            .Select(g => new MountSelection.Source(g.SourcePath, g.Rows.Where(r => r.IsSelected).Select(r => r.Revision).ToList()))
            .Where(s => s.Revisions.Count > 0).ToList());
    }

    private bool _togglingAll;

    private void Changed()
    {
        if (_togglingAll) return;
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(RevisionCount));
        OnPropertyChanged(nameof(CanMount));
        OnPropertyChanged(nameof(AllSelected));
        OnPropertyChanged(nameof(ShowSelectAll));
        OnPropertyChanged(nameof(MountLabel));
        OnPropertyChanged(nameof(SelectAllLabel));
        OnPropertyChanged(nameof(Hint));
        OnPropertyChanged(nameof(HasSeveralSources));
    }
}

/// <summary>One source's revisions; the heading shows only with several sources.</summary>
public sealed record MountRevisionGroup(string Folder, string SourcePath, IReadOnlyList<MountRevisionRow> Rows, bool ShowHeading);

/// <summary>One revision in the mount picker: "Today 14:30", "Latest",
/// "612,345 files · 190 GB" when the snapshot recorded its totals.</summary>
public sealed partial class MountRevisionRow : ObservableObject
{
    private readonly Action _changed;

    public MountRevisionRow(RevisionSummary revision, bool isLatest, DateTime now, Action changed)
    {
        Revision = revision;
        IsLatest = isLatest;
        _changed = changed;
        var local = revision.CreatedUtc.ToLocalTime();
        var en = CultureInfo.InvariantCulture;
        When = (local.Date == now.Date ? Tr.Get("Code_MountPicker_Today")
            : local.Date == now.Date.AddDays(-1) ? Tr.Get("Code_MountPicker_Yesterday")
            : local.ToString(local.Year == now.Year ? "ddd d MMM" : "ddd d MMM yyyy", Tr.NamesCulture))
            + ", " + local.ToString("HH:mm", en);
        Details = string.Join(" · ", new[]
            {
                revision.MadeOn is null ? null : revision.MadeOnLabel,
                revision.FileCount > 0 ? Tr.Plural("Code_BackupEditor_NFiles", revision.FileCount) : null,
                revision.TotalBytes > 0 ? BackupLiveProgress.Bytes(revision.TotalBytes) : null,
                // Files or folders its backup couldn't read (U403).
                revision.IsIncomplete ? revision.IncompleteLabel : null,
            }.Where(s => s is not null));
    }

    public RevisionSummary Revision { get; }
    public bool IsLatest { get; }
    public string When { get; }
    public string Details { get; }
    public bool HasDetails => Details.Length > 0;

    [ObservableProperty] private bool _isSelected;
    partial void OnIsSelectedChanged(bool value) => _changed();
}
