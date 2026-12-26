using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Backspace.Localization;
using Backspace.Models;

namespace Backspace.ViewModels;

/// <summary>The columns the list of backups sorts by.</summary>
public enum BackupColumn { Name, LastRun, Health, Destination, NextRun }

/// <summary>
/// The list of backups (U445, asked for in GitHub issue 3 by someone with 15
/// to 50 of them): one row per backup, with the counts, search, destination
/// filter, sorting and selection above it. It shows the same cards as the
/// Backups page, in the order they are in there until a column is sorted.
/// Its rows exist only while the list shows.
/// </summary>
public sealed partial class BackupListViewModel : ViewModelBase, IDisposable
{
    private readonly IReadOnlyList<BackupCardViewModel> _cards;
    private readonly Func<IReadOnlyList<BackupCardViewModel>, Task> _run;
    /// <summary>Every backup's row, by backup; <see cref="Rows"/> has those shown.</summary>
    private readonly Dictionary<string, BackupRowViewModel> _all = new(StringComparer.Ordinal);
    private bool _active;
    private bool _updating;
    private bool _queued;

    internal BackupListViewModel(IReadOnlyList<BackupCardViewModel> cards, Func<IReadOnlyList<BackupCardViewModel>, Task> run)
    {
        _cards = cards;
        _run = run;
        Counts = Enum.GetValues<BackupGroup>().Select(g => new BackupCount(this, g)).ToArray();
        Counts[0].Show(0, on: true);
        Columns = Enum.GetValues<BackupColumn>().Select(c => new BackupColumnHeader(this, c)).ToArray();
    }

    public ObservableCollection<BackupRowViewModel> Rows { get; } = new();
    /// <summary>Whether a row is still a backup's, shown or filtered out.</summary>
    internal bool Has(BackupRowViewModel row) => _all.TryGetValue(row.Card.Id, out var present) && ReferenceEquals(present, row);
    /// <summary>All, then failed first and healthy last.</summary>
    public IReadOnlyList<BackupCount> Counts { get; }
    public IReadOnlyList<BackupColumnHeader> Columns { get; }

    // ---- shown or not ----

    /// <summary>Whether the page shows the list. Hidden, it holds nothing and
    /// follows nothing.</summary>
    internal bool Active
    {
        get => _active;
        set
        {
            if (_active == value) return;
            _active = value;
            if (!value) Clear();
            else Update();
        }
    }

    private void Clear()
    {
        IsSelecting = false;
        Rows.Clear();
        foreach (var row in _all.Values) row.Dispose();
        _all.Clear();
    }

    public void Dispose() { _active = false; Clear(); }

    // ---- filters ----

    private BackupGroup _group = BackupGroup.All;
    internal BackupGroup Group
    {
        get => _group;
        set { _group = value; Update(); }
    }

    [ObservableProperty] private string _search = "";
    partial void OnSearchChanged(string value) => Update();

    /// <summary>"All destinations", then those the backups use, by name.</summary>
    public ObservableCollection<DestinationChoice> Destinations { get; } = new();
    [ObservableProperty] private DestinationChoice? _destination;
    partial void OnDestinationChanged(DestinationChoice? value) { if (!_updating) Update(); }
    /// <summary>With one destination there is nothing to choose.</summary>
    [ObservableProperty] private bool _hasSeveralDestinations;

    /// <summary>One entry of the destination filter; no <paramref name="Id"/>
    /// for all of them.</summary>
    public sealed record DestinationChoice(string Id, string Name, DestinationKind? Kind)
    {
        public override string ToString() => Name;
    }

    [ObservableProperty] private bool _isNoMatch;

    [RelayCommand]
    private void ShowAll()
    {
        _group = BackupGroup.All;
        _updating = true;
        try { Search = ""; Destination = Destinations.FirstOrDefault(); }
        finally { _updating = false; }
        Update();
    }

    // ---- sorting ----

    /// <summary>The sorted column; null for the backups' own order (Move up,
    /// Move down).</summary>
    internal BackupColumn? SortedBy { get; private set; }
    internal bool Descending { get; private set; }

    /// <summary>A click on a column: up, down, then the backups' own order.</summary>
    internal void SortBy(BackupColumn column)
    {
        (SortedBy, Descending) = SortedBy != column ? (column, false) : !Descending ? (column, true) : ((BackupColumn?)null, false);
        foreach (var header in Columns) header.Show(SortedBy == header.Column ? Descending ? "↓" : "↑" : "");
        Update();
    }

    private IEnumerable<BackupRowViewModel> Sorted(IEnumerable<BackupRowViewModel> rows)
    {
        if (SortedBy is not { } column) return rows;
        Comparison<BackupRowViewModel> compare = column switch
        {
            BackupColumn.LastRun => (a, b) => b.Card.RowLastRunAt.CompareTo(a.Card.RowLastRunAt), // the newest first
            BackupColumn.Health => (a, b) => HealthRank(a) is var x && HealthRank(b) is var y && x != y ? x.CompareTo(y) // the worst first
                : a.Card.RowHealthAt.CompareTo(b.Card.RowHealthAt),
            BackupColumn.Destination => (a, b) => string.Compare(a.Destination, b.Destination, StringComparison.CurrentCultureIgnoreCase),
            BackupColumn.NextRun => (a, b) => (a.NextRunAt ?? DateTime.MaxValue).CompareTo(b.NextRunAt ?? DateTime.MaxValue), // the soonest first
            _ => (a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase),
        };
        var by = Comparer<BackupRowViewModel>.Create(Descending ? (a, b) => compare(b, a) : compare);
        return rows.OrderBy(r => r, by); // stable: equal ones stay in the backups' own order
    }

    private static int HealthRank(BackupRowViewModel row) => row.Card.VerifyClass switch { "fail" => 0, "stale" => 1, "never" => 2, "ok" => 4, _ => 3 };

    // ---- rows ----

    /// <summary>The backups changed, or what one says.</summary>
    internal void OnRowChanged()
    {
        if (!_active || _updating || _queued) return;
        // Several at once, a run's start for one, make one update.
        _queued = true;
        Dispatcher.UIThread.Post(() => { _queued = false; Update(); }, DispatcherPriority.Background);
    }

    internal void Update()
    {
        if (!_active || _updating) return;
        _updating = true;
        try
        {
            var present = _cards.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var gone in _all.Where(r => !present.Contains(r.Key) || !_cards.Contains(r.Value.Card)).ToList()) { gone.Value.Dispose(); _all.Remove(gone.Key); }
            var every = _cards.Select(c => _all.TryGetValue(c.Id, out var row) ? row : _all[c.Id] = new BackupRowViewModel(c, this)).ToList();

            foreach (var count in Counts)
                count.Show(count.Group == BackupGroup.All ? every.Count : every.Count(r => r.Group == count.Group), count.Group == _group);
            UpdateDestinations(every);

            var words = Search.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var shown = Sorted(every.Where(r => (_group == BackupGroup.All || r.Group == _group)
                && (Destination is not { Id.Length: > 0 } d || r.Card.Destinations.Any(x => x.Id == d.Id)) && r.Matches(words))).ToList();
            Show(shown);
            // What is out of sight is neither open nor selected.
            foreach (var hidden in every.Except(shown)) { hidden.IsOpen = false; hidden.IsSelected = false; }
            IsNoMatch = shown.Count == 0 && every.Count > 0;
        }
        finally { _updating = false; }
        OnSelectionChanged();
    }

    /// <summary>Changes only the rows that change: the others keep their place,
    /// their focus and their open card.</summary>
    private void Show(IReadOnlyList<BackupRowViewModel> rows)
    {
        var keep = rows.ToHashSet();
        for (var i = Rows.Count - 1; i >= 0; i--)
            if (!keep.Contains(Rows[i])) Rows.RemoveAt(i);
        for (var i = 0; i < rows.Count; i++)
        {
            if (i < Rows.Count && ReferenceEquals(Rows[i], rows[i])) continue;
            var at = Rows.IndexOf(rows[i]);
            if (at < 0) Rows.Insert(i, rows[i]);
            else Rows.Move(at, i);
        }
    }

    private void UpdateDestinations(IReadOnlyList<BackupRowViewModel> rows)
    {
        var used = rows.SelectMany(r => r.Card.Destinations).Where(d => d.Id.Length > 0).DistinctBy(d => d.Id)
            .OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).Select(d => new DestinationChoice(d.Id, d.Name, d.Kind));
        List<DestinationChoice> wanted = [new("", Tr.Get("Code_BackupList_AllDestinations"), null), .. used];
        HasSeveralDestinations = wanted.Count > 2;
        if (Destinations.SequenceEqual(wanted)) return;
        var chosen = Destination?.Id;
        Destinations.Clear();
        foreach (var choice in wanted) Destinations.Add(choice);
        Destination = Destinations.FirstOrDefault(d => d.Id == chosen) ?? Destinations[0];
    }

    internal void OnRowOpened(BackupRowViewModel opened)
    {
        foreach (var row in Rows) if (!ReferenceEquals(row, opened)) row.IsOpen = false;
    }

    /// <summary>The row of a backup a notice points at, shown whatever the
    /// filters were, and open.</summary>
    internal BackupRowViewModel? Reveal(string backupId)
    {
        if (Rows.All(r => r.Card.Id != backupId)) ShowAll();
        var row = Rows.FirstOrDefault(r => r.Card.Id == backupId);
        if (row is not null && !IsSelecting) row.IsOpen = true;
        return row;
    }

    // ---- running several ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotSelecting))]
    private bool _isSelecting;
    public bool IsNotSelecting => !IsSelecting;
    partial void OnIsSelectingChanged(bool value)
    {
        foreach (var row in _all.Values) { row.IsSelected = false; if (value) row.IsOpen = false; }
        OnSelectionChanged();
    }

    [ObservableProperty] private string _selectedLabel = "";
    [ObservableProperty] private string _runSelectedLabel = "";
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunSelectedCommand))]
    private bool _canRunSelected;
    /// <summary>Every row shown is selected: the box above them is ticked.</summary>
    [ObservableProperty] private bool _areAllSelected;

    private List<BackupCardViewModel> Selected() => Rows.Where(r => r.IsSelected).Select(r => r.Card).ToList();

    internal void OnSelectionChanged()
    {
        if (_updating) return;
        var selected = Selected();
        // One already running is not started again.
        var ready = selected.Count(c => c.CanRunNow);
        SelectedLabel = Tr.Plural("Code_BackupList_Selected", selected.Count);
        RunSelectedLabel = ready == 0 ? Tr.Get("BackupCard_RunNow") : Tr.Format("Code_BackupList_RunSelected", ready);
        CanRunSelected = ready > 0;
        AreAllSelected = Rows.Count > 0 && selected.Count == Rows.Count;
    }

    [RelayCommand] private void Select() => IsSelecting = true;
    [RelayCommand] private void StopSelecting() => IsSelecting = false;

    /// <summary>Selects the rows shown, or none when all of them are.</summary>
    [RelayCommand]
    private void SelectAllShown()
    {
        var on = !AreAllSelected;
        _updating = true;
        try { foreach (var row in Rows) row.IsSelected = on; }
        finally { _updating = false; }
        OnSelectionChanged();
    }

    /// <summary>Runs the selected backups as Run now does each, in the
    /// backups' own order; those sharing a destination wait their turn.</summary>
    [RelayCommand(CanExecute = nameof(CanRunSelected))]
    private async Task RunSelected()
    {
        var selected = Selected().Where(c => c.CanRunNow).ToHashSet();
        var inOrder = _cards.Where(selected.Contains).ToList();
        IsSelecting = false;
        await _run(inOrder);
    }
}

/// <summary>A count above the list, "Failed 2": shows only those; clicked
/// again, all of them.</summary>
public sealed partial class BackupCount : ObservableObject
{
    private readonly BackupListViewModel _list;
    public BackupGroup Group { get; }
    public string Label { get; }

    internal BackupCount(BackupListViewModel list, BackupGroup group)
    {
        _list = list;
        Group = group;
        Label = Tr.Get(group switch
        {
            BackupGroup.Failed => "Code_BackupList_CountFailed",
            BackupGroup.Attention => "Code_BackupList_CountAttention",
            BackupGroup.Running => "Code_BackupList_CountRunning",
            BackupGroup.NotRunYet => "Code_BackupList_CountNotRunYet",
            BackupGroup.Healthy => "Code_BackupList_CountHealthy",
            _ => "Code_BackupList_CountAll",
        });
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsShown), nameof(SpokenLabel))]
    private int _count;
    private bool _isOn;
    /// <summary>Set by a click: on shows only these, off shows all.</summary>
    public bool IsOn
    {
        get => _isOn;
        set => _list.Group = value ? Group : BackupGroup.All;
    }
    /// <summary>A state no backup is in takes no room, unless it is chosen.</summary>
    public bool IsShown => Group == BackupGroup.All || Count > 0 || _isOn;
    public string SpokenLabel => Label + " " + Count.ToString(System.Globalization.CultureInfo.CurrentCulture);

    internal void Show(int count, bool on)
    {
        Count = count;
        _isOn = on;
        // Also when unchanged: All clicked while on would otherwise look off.
        OnPropertyChanged(nameof(IsOn));
        OnPropertyChanged(nameof(IsShown));
    }
}

/// <summary>A column's title, clicked to sort by it.</summary>
public sealed partial class BackupColumnHeader : ObservableObject
{
    private readonly BackupListViewModel _list;
    public BackupColumn Column { get; }
    public string Label { get; }

    internal BackupColumnHeader(BackupListViewModel list, BackupColumn column)
    {
        _list = list;
        Column = column;
        Label = Tr.Get(column switch
        {
            BackupColumn.LastRun => "BackupCard_LastBackup",
            BackupColumn.Health => "Code_BackupList_Health",
            BackupColumn.Destination => "Code_BackupList_Destination",
            BackupColumn.NextRun => "Code_BackupList_NextRun",
            _ => "Code_BackupList_Backup",
        });
    }

    /// <summary>"↑" or "↓" on the sorted column.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SpokenLabel))]
    private string _arrow = "";
    public string SpokenLabel => Arrow.Length == 0 ? Label : Tr.Format(Arrow == "↑" ? "Code_BackupList_SortedUp" : "Code_BackupList_SortedDown", Label);

    internal void Show(string arrow) => Arrow = arrow;

    [RelayCommand] private void Sort() => _list.SortBy(Column);
}
