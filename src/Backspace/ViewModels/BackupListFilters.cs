using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Backspace.Localization;
using Backspace.Models;

namespace Backspace.ViewModels;

/// <summary>How a filter shows its choices: rows with a status icon, tiles
/// with a destination's icon, or chips of which one can be chosen.</summary>
public enum BackupFilterLook { Rows, Tiles, Chips }

/// <summary>
/// One question a column of the list of backups can be filtered by (U449):
/// "Result", "When", "Destination". It offers only what the backups have now,
/// with how many; nothing chosen shows them all, several show any of them.
/// </summary>
public sealed partial class BackupFilter : ObservableObject
{
    /// <summary>A choice as the backups make it: what is said of them now.</summary>
    internal sealed record Choice(string Key, string Label, string Icon = "", string Tip = "", DestinationKind? Kind = null);

    private readonly BackupListViewModel _list;
    private readonly Func<IReadOnlyList<BackupRowViewModel>, IEnumerable<Choice>> _choices;
    private readonly Func<BackupRowViewModel, IEnumerable<string>> _keys;
    private readonly HashSet<string> _chosen = new(StringComparer.Ordinal);

    internal BackupFilter(BackupListViewModel list, string title, BackupFilterLook look, Func<IReadOnlyList<BackupRowViewModel>, IEnumerable<Choice>> choices,
        Func<BackupRowViewModel, IEnumerable<string>> keys)
        => (_list, Title, Look, _choices, _keys) = (list, Tr.Get(title), look, choices, keys);

    public string Title { get; }
    public BackupFilterLook Look { get; }
    public ObservableCollection<BackupFilterOption> Options { get; } = new();
    /// <summary>With one possible answer there is nothing to choose.</summary>
    [ObservableProperty] private bool _isShown;
    public bool IsOn => _chosen.Count > 0;
    /// <summary>"Dropbox, Wasabi": for the column's hover.</summary>
    internal string Said => string.Join(", ", Options.Where(o => o.IsOn).Select(o => o.Label));

    internal bool Passes(BackupRowViewModel row) => _chosen.Count == 0 || _keys(row).Any(_chosen.Contains);
    internal bool Has(string key) => _chosen.Contains(key);

    internal void Choose(string key, bool on)
    {
        if (on == _chosen.Contains(key)) return;
        if (Look == BackupFilterLook.Chips) _chosen.Clear();
        if (on) _chosen.Add(key); else _chosen.Remove(key);
        _list.OnFilterChanged();
    }

    internal void Clear() => _chosen.Clear();

    private readonly List<(Choice Choice, HashSet<BackupRowViewModel> Rows)> _offered = new();

    /// <summary>What there is to choose from now.</summary>
    /// <param name="every">All backups.</param>
    internal void Offer(IReadOnlyList<BackupRowViewModel> every)
    {
        _offered.Clear();
        var having = every.SelectMany(r => _keys(r).Distinct().Select(k => (Key: k, Row: r))).ToLookup(x => x.Key, x => x.Row);
        foreach (var choice in _choices(every))
        {
            var rows = having[choice.Key].ToHashSet();
            // A time all or none of them are in, or the same as one before it,
            // tells nothing apart.
            var tells = rows.Count > 0 && (Look != BackupFilterLook.Chips || rows.Count < every.Count && !_offered.Any(o => rows.SetEquals(o.Rows)));
            if (!tells && !_chosen.Contains(choice.Key)) continue;
            _offered.Add((choice, rows));
        }
        // A destination that is gone can't stay chosen: nothing would show, and
        // nothing say why.
        _chosen.IntersectWith(_offered.Select(o => o.Choice.Key));
    }

    /// <summary>Shows them, with how many each would show.</summary>
    /// <param name="others">Those every other filter leaves.</param>
    internal void Show(IReadOnlySet<BackupRowViewModel> others)
    {
        var known = _offered.Select(o => o.Choice.Key).ToHashSet(StringComparer.Ordinal);
        for (var i = Options.Count - 1; i >= 0; i--) if (!known.Contains(Options[i].Key)) Options.RemoveAt(i);
        for (var i = 0; i < _offered.Count; i++)
        {
            var (choice, rows) = _offered[i];
            var option = Options.FirstOrDefault(o => o.Key == choice.Key);
            if (option is null) Options.Insert(i, option = new BackupFilterOption(this, choice.Key));
            else if (Options.IndexOf(option) is var at && at != i) Options.Move(at, i);
            option.Show(choice, rows.Count(others.Contains));
        }
        IsShown = IsOn || Options.Count >= (Look == BackupFilterLook.Chips ? 1 : 2);
    }
}

/// <summary>One choice of a filter: "Failed 2", "Dropbox, 6 backups".</summary>
public sealed partial class BackupFilterOption : ObservableObject
{
    private readonly BackupFilter _filter;
    public string Key { get; }
    internal BackupFilterOption(BackupFilter filter, string key) => (_filter, Key) = (filter, key);

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(SpokenLabel))] private string _label = "";
    [ObservableProperty] private string _icon = "";
    [ObservableProperty] private string? _tip;
    [ObservableProperty] private DestinationKind? _kind;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(SpokenLabel), nameof(CountLabel), nameof(HasNone))] private int _count;
    /// <summary>"6 backups", under a destination's name.</summary>
    public string CountLabel => Tr.Plural("Code_BackupList_Backups", Count);
    /// <summary>None with the other filters as they are: still there, faded,
    /// so the choices don't jump about.</summary>
    public bool HasNone => Count == 0;
    public string SpokenLabel => Label + ", " + CountLabel;
    public bool IsOn { get => _filter.Has(Key); set => _filter.Choose(Key, value); }

    internal void Show(BackupFilter.Choice choice, int count)
    {
        (Label, Icon, Tip, Kind, Count) = (choice.Label, choice.Icon, choice.Tip.Length > 0 ? choice.Tip : null, choice.Kind, count);
        OnPropertyChanged(nameof(IsOn));
    }
}

/// <summary>A column's title. A click opens what it can do: sort by it, and
/// show only some of it (U449).</summary>
public sealed partial class BackupColumnHeader : ObservableObject
{
    public BackupListViewModel List { get; }
    public BackupColumn Column { get; }
    public string Label { get; }

    internal BackupColumnHeader(BackupListViewModel list, BackupColumn column)
    {
        List = list;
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

    /// <summary>What its menu filters by. In a small window those of the
    /// columns that left are here too: nothing can't be reached.</summary>
    public ObservableCollection<BackupFilter> Filters { get; } = new();
    public bool ShowsFilters => Filters.Any(f => f.IsShown);
    /// <summary>The search is the backups' own column's.</summary>
    public bool HasSearch => Column == BackupColumn.Name;

    // ---- sorting ----

    public string FirstLabel => Tr.Get(Column switch
    {
        BackupColumn.LastRun => "Code_BackupList_NewestFirst",
        BackupColumn.Health => "Code_BackupList_ProblemsFirst",
        BackupColumn.NextRun => "Code_BackupList_SoonestFirst",
        _ => "Code_BackupList_AToZ",
    });
    public string LastLabel => Tr.Get(Column switch
    {
        BackupColumn.LastRun => "Code_BackupList_OldestFirst",
        BackupColumn.Health => "Code_BackupList_ProblemsLast",
        BackupColumn.NextRun => "Code_BackupList_LatestFirst",
        _ => "Code_BackupList_ZToA",
    });
    /// <summary>Clicked while on: the backups' own order again.</summary>
    public bool IsFirst { get => List.SortedBy == Column && !List.Descending; set => List.Sort(value ? Column : null, false); }
    public bool IsLast { get => List.SortedBy == Column && List.Descending; set => List.Sort(value ? Column : null, true); }

    // ---- what the title says ----

    /// <summary>"↑" or "↓" on the sorted column.</summary>
    public string Arrow => IsFirst ? "↑" : IsLast ? "↓" : "";
    public bool IsSorted => List.SortedBy == Column;
    public bool IsFiltered => Filters.Any(f => f.IsOn) || HasSearch && List.Search.Trim().Length > 0;
    public bool IsPlain => !IsSorted && !IsFiltered;
    /// <summary>"Sort and filter", or what it shows only: "Dropbox, Wasabi".</summary>
    public string Tip => IsFiltered
        ? Tr.Format("Code_BackupList_ShowsOnly", string.Join(" · ", Filters.Where(f => f.IsOn).Select(f => f.Said).Prepend(HasSearch && List.Search.Trim() is { Length: > 0 } s ? $"\"{s}\"" : "").Where(t => t.Length > 0)))
        : Tr.Get("Code_BackupList_SortAndFilter");
    public string SpokenLabel => (Arrow switch
    {
        "↑" => Tr.Format("Code_BackupList_SortedUp", Label),
        "↓" => Tr.Format("Code_BackupList_SortedDown", Label),
        _ => Label,
    }) + ". " + Tip;
    /// <summary>"3 of 15 backups", at the menu's foot.</summary>
    public string ShownLabel => Tr.Format("Code_BackupList_ShownOf", List.Rows.Count.ToString(CultureInfo.CurrentCulture), List.Counts[0].OfAll.ToString(CultureInfo.CurrentCulture));

    internal void Refresh() => OnPropertyChanged(string.Empty);

    /// <summary>Only this column's filters; its sorting stays.</summary>
    [RelayCommand]
    private void Clear()
    {
        foreach (var filter in Filters) filter.Clear();
        if (HasSearch) List.Search = "";
        List.OnFilterChanged();
    }
}
