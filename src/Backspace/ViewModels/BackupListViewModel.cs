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
/// to 50 of them): one row per backup, with the counts and selection above it,
/// and sorting, search and filters under its column titles (U449). It shows the same cards as the
/// Backups page, in the order they are in there until a column is sorted.
/// Its rows exist only while the list shows.
/// </summary>
public sealed partial class BackupListViewModel : ViewModelBase, IDisposable
{
    private readonly IReadOnlyList<BackupCardViewModel> _cards;
    /// <summary>Runs these, and says which it started.</summary>
    private readonly Func<IReadOnlyList<BackupCardViewModel>, Task<IReadOnlyCollection<BackupCardViewModel>>> _run;
    /// <summary>Every backup's row, by backup; <see cref="Rows"/> has those shown.</summary>
    private readonly Dictionary<string, BackupRowViewModel> _all = new(StringComparer.Ordinal);
    private bool _active;
    private bool _updating;
    private bool _queued;

    internal BackupListViewModel(IReadOnlyList<BackupCardViewModel> cards, Func<IReadOnlyList<BackupCardViewModel>, Task<IReadOnlyCollection<BackupCardViewModel>>> run)
    {
        _cards = cards;
        _run = run;
        Counts = Enum.GetValues<BackupGroup>().Select(g => new BackupCount(this, g)).ToArray();
        Counts[0].Show(0, on: true, 0);
        Columns = Enum.GetValues<BackupColumn>().Select(c => new BackupColumnHeader(this, c)).ToArray();
        _filters = MakeFilters();
        PlaceFilters();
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
    /// <summary>What the chosen count showed since it was chosen: running a
    /// failed backup, or its end, doesn't take its row away under the pointer.
    /// Until another count or search, or the page is opened again.</summary>
    private readonly HashSet<BackupRowViewModel> _kept = new();
    internal BackupGroup Group
    {
        get => _group;
        set { _group = value; _kept.Clear(); Update(); }
    }

    /// <summary>Whether something hides some of the backups.</summary>
    private bool IsFiltered => _group != BackupGroup.All || HasFilters;
    /// <summary>Whether a column title's search or filters do.</summary>
    public bool HasFilters => Search.Trim().Length > 0 || _filters.Values.Any(f => f.IsOn);
    /// <summary>All backups, in their own order: a move up or down shows.</summary>
    internal bool InOwnOrder => SortedBy is null && !IsFiltered;

    [ObservableProperty] private string _search = "";
    partial void OnSearchChanged(string value) { if (!_updating) _kept.Clear(); Update(); }

    /// <summary>The page is opened again: only what the count has now.</summary>
    internal void OnOpened() { _kept.Clear(); _passed.Clear(); Update(); }

    // ---- what each column filters by ----

    internal enum FilterKind { Result, LastRunWhen, Health, HealthWhen, Destination, NextRunWhen, Schedule }
    private readonly IReadOnlyDictionary<FilterKind, BackupFilter> _filters;
    /// <summary>As <see cref="_kept"/>, for the columns' filters: a failed
    /// backup that runs again stays among those that failed.</summary>
    private readonly HashSet<BackupRowViewModel> _passed = new();
    internal BackupFilter Filter(FilterKind kind) => _filters[kind];

    internal void OnFilterChanged() { _passed.Clear(); _kept.Clear(); Update(); }

    private Dictionary<FilterKind, BackupFilter> MakeFilters()
    {
        // "Failed · {0}": the word the rows use, without its age.
        static string Word(string key) => Tr.Get("Code_BackupList_" + key).Split(" · ")[0];
        static DateTime Now() => DateTime.UtcNow;
        BackupFilter.Choice[] results = [new("fail", Word("Failed"), "fail"), new("warn", Word("Warnings"), "warn"), new("skipped", Word("Skipped"), "skipped"), new("missed", Word("Overdue"), "warn"),
            new("setup", Tr.Get("Code_BackupList_NeedsSetup"), "warn"), new("stopped", Word("Stopped"), "stopped"), new("never", Tr.Get("Code_BackupCard_NeverRun"), "idle"), new("ok", Tr.Get("Code_BackupList_Successful"), "ok")];
        BackupFilter.Choice[] checks = [new("fail", Word("Failed"), "fail"), new("overdue", Tr.Get("Code_BackupList_CheckOverdue"), "stale"), new("incomplete", Word("Incomplete"), "stale"),
            new("never", Tr.Get("Code_BackupList_NotChecked"), "never"), new("none", Tr.Get("Code_BackupList_NoChecks"), "none"), new("ok", Tr.Get("Code_BackupList_Passed"), "ok")];
        BackupFilter.Choice[] ages = [new("1", Tr.Get("Code_BackupList_Last24Hours")), new("7", Tr.Get("Code_BackupList_Last7Days")), new("7+", Tr.Get("Code_BackupList_Over7DaysAgo")), new("30+", Tr.Get("Code_BackupList_Over30DaysAgo"))];
        BackupFilter.Choice[] times = [new("1", Tr.Get("Code_BackupList_Next24Hours")), new("7", Tr.Get("Code_BackupList_Next7Days")), new("7+", Tr.Get("Code_BackupList_InOver7Days"))];
        static IEnumerable<string> Age(DateTime at)
        {
            if (at == DateTime.MinValue) yield break;
            var days = (Now() - at).TotalDays;
            if (days <= 1) yield return "1";
            yield return days <= 7 ? "7" : "7+";
            if (days > 30) yield return "30+";
        }
        static IEnumerable<string> Until(DateTime? at)
        {
            if (at is not { } next) yield break;
            var days = (next - DateTime.Now).TotalDays;
            if (days <= 1) yield return "1";
            yield return days <= 7 ? "7" : "7+";
        }
        BackupFilter New(string title, BackupFilterLook look, Func<IReadOnlyList<BackupRowViewModel>, IEnumerable<BackupFilter.Choice>> choices, Func<BackupRowViewModel, IEnumerable<string>> keys) => new(this, title, look, choices, keys);
        return new()
        {
            [FilterKind.Result] = New("Code_BackupList_Result", BackupFilterLook.Rows, _ => results, r => r.Card.RowResult is { Length: > 0 } k ? [k] : []),
            [FilterKind.LastRunWhen] = New("Code_BackupList_When", BackupFilterLook.Chips, _ => ages, r => Age(r.Card.RowLastEndedAt)),
            [FilterKind.Health] = New("Code_BackupList_Health", BackupFilterLook.Rows, _ => checks, r => r.Card.RowCheckResult is { Length: > 0 } k ? [k] : []),
            [FilterKind.HealthWhen] = New("Code_BackupList_LastCheck", BackupFilterLook.Chips, _ => ages, r => Age(r.Card.RowHealthAt)),
            [FilterKind.Destination] = New("Code_BackupList_Destination", BackupFilterLook.Tiles, UsedDestinations,
                r => r.HasNoDestination ? [""] : r.Card.Destinations.Select(d => d.Id).Where(id => id.Length > 0)),
            [FilterKind.NextRunWhen] = New("Code_BackupList_When", BackupFilterLook.Chips, _ => times, r => Until(r.NextRunAt)),
            // As the rows word it: "Daily", "Every 4h", "Manual only".
            [FilterKind.Schedule] = New("Code_BackupList_Schedule", BackupFilterLook.Rows, rows => rows.Select(r => r.ScheduleWord).Where(w => w.Length > 0).Distinct().OrderByDescending(w => rows.Count(r => r.ScheduleWord == w)).Select(w => new BackupFilter.Choice(w, w)),
                r => r.ScheduleWord.Length > 0 ? [r.ScheduleWord] : []),
        };
    }

    private static IEnumerable<BackupFilter.Choice> UsedDestinations(IReadOnlyList<BackupRowViewModel> rows)
        => rows.SelectMany(r => r.Card.Destinations).Where(d => d.Id.Length > 0).DistinctBy(d => d.Id).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(d => new BackupFilter.Choice(d.Id, d.Name, Tip: d.DisplayLabel == d.Name ? d.Name : d.Name + "\n" + d.DisplayLabel, Kind: d.Kind))
            .Append(new("", Tr.Get("Code_BackupList_NoDestination"), "warn"));

    /// <summary>Each under its column; in a small window health and destination
    /// have none, and are under the last backup's and the name's.</summary>
    private void PlaceFilters()
    {
        FilterKind[][] places = IsNarrow
            ? [[FilterKind.Destination], [FilterKind.Result, FilterKind.LastRunWhen, FilterKind.Health], [], [], [FilterKind.NextRunWhen, FilterKind.Schedule]]
            : [[], [FilterKind.Result, FilterKind.LastRunWhen], [FilterKind.Health, FilterKind.HealthWhen], [FilterKind.Destination], [FilterKind.NextRunWhen, FilterKind.Schedule]];
        foreach (var header in Columns)
        {
            header.Filters.Clear();
            foreach (var kind in places[(int)header.Column]) header.Filters.Add(_filters[kind]);
            header.Refresh();
        }
    }

    [ObservableProperty] private bool _isNoMatch;

    [RelayCommand]
    private void ShowAll()
    {
        _group = BackupGroup.All;
        ClearFilters();
    }

    /// <summary>What the column titles hold back; the chosen count stays.</summary>
    [RelayCommand]
    private void ClearFilters()
    {
        _updating = true;
        try { Search = ""; foreach (var filter in _filters.Values) filter.Clear(); }
        finally { _updating = false; }
        OnFilterChanged();
    }

    // ---- sorting ----

    /// <summary>The sorted column; null for the backups' own order (Move up,
    /// Move down).</summary>
    internal BackupColumn? SortedBy { get; private set; }
    internal bool Descending { get; private set; }

    /// <summary>By a column, or in the backups' own order.</summary>
    internal void Sort(BackupColumn? column, bool descending = false)
    {
        (SortedBy, Descending) = (column, column is not null && descending);
        Update();
    }

    private bool _isNarrow;
    /// <summary>In a small window, health and destination have no column: the
    /// last backup's says a check needs a look, and neither can be sorted by.</summary>
    internal bool IsNarrow
    {
        get => _isNarrow;
        set
        {
            if (_isNarrow == value) return;
            _isNarrow = value;
            if (value && SortedBy is BackupColumn.Health or BackupColumn.Destination)
            {
                (SortedBy, Descending) = (null, false);
            }
            PlaceFilters();
            foreach (var row in _all.Values) row.Refresh();
            Update();
        }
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

            var words = Search.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            _passed.RemoveWhere(r => !_all.ContainsValue(r));
            var filters = _filters.Values.ToList();
            foreach (var filter in filters) filter.Offer(every);
            var matching = every.Where(r => r.Matches(words)).ToHashSet();
            var failing = every.ToDictionary(r => r, r => filters.Where(f => !f.Passes(r)).ToList());
            foreach (var filter in filters)
                filter.Show(every.Where(r => matching.Contains(r) && r.IsIn(_group) && failing[r].All(f => ReferenceEquals(f, filter))).ToHashSet());
            _passed.UnionWith(every.Where(r => failing[r].Count == 0));
            var found = every.Where(r => _passed.Contains(r) && matching.Contains(r)).ToList();
            // The counts are of what the search and the filters leave.
            foreach (var count in Counts) count.Show(found.Count(r => r.IsIn(count.Group)), count.Group == _group, every.Count(r => r.IsIn(count.Group)));
            _kept.RemoveWhere(r => !_all.ContainsValue(r));
            _kept.UnionWith(every.Where(r => r.IsIn(_group)));
            var shown = Sorted(found.Where(_kept.Contains)).ToList();
            Show(shown);
            foreach (var hidden in every.Except(shown)) hidden.IsOpen = false;
            IsNoMatch = shown.Count == 0 && every.Count > 0;
            foreach (var header in Columns) header.Refresh();
            OnPropertyChanged(nameof(HasFilters));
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

    /// <summary>A row opens, before the page has moved: the page keeps it where
    /// it is and brings its card into view.</summary>
    internal event Action<BackupRowViewModel>? RowOpening;

    internal void OnRowOpened(BackupRowViewModel opened)
    {
        RowOpening?.Invoke(opened);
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
    /// <summary>Without those already running, for a small window: the button
    /// says how many will start.</summary>
    [ObservableProperty] private string _shortSelectedLabel = "";
    public string AllLabel => Counts[0].Label;
    [ObservableProperty] private string _runSelectedLabel = "";
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunSelectedCommand))]
    private bool _canRunSelected;
    /// <summary>The box above them: ticked when every row shown is selected,
    /// half ticked (null) when some are.</summary>
    [ObservableProperty] private bool? _areAllSelected = false;

    /// <summary>Also those a filter hides now: two searches can select two.</summary>
    private List<BackupCardViewModel> Selected() => _all.Values.Where(r => r.IsSelected).Select(r => r.Card).ToList();

    internal void OnSelectionChanged()
    {
        if (_updating) return;
        var selected = Selected();
        // One already running is not started again.
        var ready = selected.Count(c => c.CanRunNow);
        var busy = selected.Count(c => c.IsRunning);
        var hidden = selected.Count - Rows.Count(r => r.IsSelected);
        SelectedLabel = Tr.Plural("Code_BackupList_Selected", selected.Count)
            + (busy > 0 ? " · " + Tr.Format("Code_BackupList_SelectedBusy", busy) : "")
            + (hidden > 0 ? " · " + Tr.Format("Code_BackupList_SelectedHidden", hidden) : "");
        ShortSelectedLabel = Tr.Plural("Code_BackupList_Selected", selected.Count)
            + (hidden > 0 ? " · " + Tr.Format("Code_BackupList_SelectedHidden", hidden) : "");
        RunSelectedLabel = ready == 0 ? Tr.Get("BackupCard_RunNow") : Tr.Format("Code_BackupList_RunSelected", ready);
        CanRunSelected = ready > 0;
        var here = Rows.Count(r => r.IsSelected);
        AreAllSelected = here == 0 ? false : here == Rows.Count ? true : null;
    }

    [RelayCommand] private void Select() => IsSelecting = true;
    [RelayCommand] private void StopSelecting() => IsSelecting = false;

    /// <summary>Selects the rows shown, or none when all of them are.</summary>
    [RelayCommand]
    private void SelectAllShown()
    {
        var on = AreAllSelected != true;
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
        var started = await _run(inOrder);
        // "Not now" keeps what was selected; a destination still not set up,
        // the backups that need it.
        if (started.Count == 0) return;
        var left = inOrder.Except(started).ToHashSet();
        if (left.Count == 0) { IsSelecting = false; return; }
        _updating = true;
        try { foreach (var row in _all.Values) row.IsSelected = left.Contains(row.Card); }
        finally { _updating = false; }
        OnSelectionChanged();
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
            BackupGroup.Queued => "Code_BackupCard_Queued3",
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
    /// <summary>What it counts: a failed backup that runs again is in two.</summary>
    public string Tip => Tr.Get(Group switch
    {
        BackupGroup.Failed => "Code_BackupList_TipFailed",
        BackupGroup.Attention => "Code_BackupList_TipAttention",
        BackupGroup.Running => "Code_BackupList_TipRunning",
        BackupGroup.Queued => "Code_BackupList_TipQueued",
        BackupGroup.NotRunYet => "Code_BackupList_TipNotRunYet",
        BackupGroup.Healthy => "Code_BackupList_TipHealthy",
        _ => "Code_BackupList_TipAll",
    });
    /// <summary>Shown as its icon where all seven don't fit in words: what
    /// the rows use for the same.</summary>
    internal int IconFrom => Group switch { BackupGroup.Running or BackupGroup.Queued => 1, BackupGroup.NotRunYet => 2, _ => int.MaxValue };
    /// <summary>Its count of all backups, whatever the search: the toolbar's
    /// room doesn't change while you type.</summary>
    internal int OfAll { get; private set; }

    internal void Show(int count, bool on, int ofAll)
    {
        OfAll = ofAll;
        Count = count;
        _isOn = on;
        // Also when unchanged: All clicked while on would otherwise look off.
        OnPropertyChanged(nameof(IsOn));
        OnPropertyChanged(nameof(IsShown));
    }
}
