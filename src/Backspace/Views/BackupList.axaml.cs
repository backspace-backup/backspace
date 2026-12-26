using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.Templates;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Backspace.ViewModels;

namespace Backspace.Views;

/// <summary>Backups as a list, one row each (U445).</summary>
public partial class BackupList : UserControl
{
    /// <summary>Below this width the health and destination columns leave.</summary>
    internal const double NarrowBelow = 780;

    public static readonly StyledProperty<bool> IsNarrowProperty = AvaloniaProperty.Register<BackupList, bool>(nameof(IsNarrow));
    public bool IsNarrow { get => GetValue(IsNarrowProperty); private set => SetValue(IsNarrowProperty, value); }

    public BackupList()
    {
        InitializeComponent();
        SizeChanged += (_, e) =>
        {
            IsNarrow = e.NewSize.Width < NarrowBelow;
            Stack();
        };
        // The counts come and go, and their words are longer in some languages.
        CountsList.LayoutUpdated += (_, _) => Stack();
        DataContextChanged += (_, _) => Follow((DataContext as BackupsViewModel)?.List);
    }

    // ---- rows ----

    // A row costs far more to make than to move, and searching or sorting fifty
    // of them made them all again (U445). So each is made once and kept while
    // the list shows: out of sight when filtered out, moved when sorted.
    private BackupListViewModel? _list;
    private readonly Dictionary<BackupRowViewModel, Control> _made = new();
    private bool _syncQueued;
    /// <summary>Rows made before the first are shown: more than fit a usual
    /// window. The others follow a few at a time.</summary>
    private const int AtOnce = 20, Then = 5;

    private void Follow(BackupListViewModel? list)
    {
        if (ReferenceEquals(list, _list)) return;
        if (_list is not null) _list.Rows.CollectionChanged -= OnRowsChanged;
        _list = list;
        if (_list is not null) _list.Rows.CollectionChanged += OnRowsChanged;
        SyncRows();
    }

    private void OnRowsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => QueueSync(DispatcherPriority.Loaded);

    private void QueueSync(DispatcherPriority priority)
    {
        if (_syncQueued) return;
        _syncQueued = true;
        Dispatcher.UIThread.Post(() => { if (_syncQueued) SyncRows(); }, priority);
    }

    /// <summary>Makes the rows on the page those of the list, in its order.</summary>
    /// <param name="all">Every one now, instead of the last ones in a moment.</param>
    private void SyncRows(bool all = false)
    {
        _syncQueued = false;
        var rows = _list?.Rows.ToList() ?? [];
        foreach (var gone in _made.Keys.Where(r => _list?.Has(r) != true).ToList())
        {
            RowsList.Children.Remove(_made[gone]);
            _made.Remove(gone);
        }
        var shown = rows.ToHashSet();
        foreach (var (row, control) in _made) control.IsVisible = shown.Contains(row);
        var budget = all ? int.MaxValue : _made.Count == 0 ? AtOnce : Then;
        var place = 0;
        foreach (var row in rows)
        {
            if (!_made.TryGetValue(row, out var control))
            {
                if (budget-- <= 0) { QueueSync(DispatcherPriority.Background); continue; }
                control = ((DataTemplate)Resources["Row"]!).Build(row)!;
                control.DataContext = row;
                _made[row] = control;
                RowsList.Children.Insert(place, control);
            }
            else if (RowsList.Children.IndexOf(control) is var at && at != place) RowsList.Children.Move(at, place);
            place++;
        }
    }

    private Border? LineOf(int index) => _list is { } list && index >= 0 && index < list.Rows.Count && _made.TryGetValue(list.Rows[index], out var row)
        ? row.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("list-row")) : null;

    /// <summary>Search, destination and Select go under the counts when the two
    /// don't fit side by side, rather than leaving one count on a line alone.</summary>
    private void Stack()
    {
        if (CountsList.ItemsPanelRoot is not { } counts || Bounds.Width <= 0) return;
        const double search = 150, gaps = 18;
        var wanted = counts.Children.Sum(c => c.DesiredSize.Width) + search + DestinationFilter.DesiredSize.Width + SelectButton.DesiredSize.Width + gaps;
        Classes.Set("stacked", wanted > Bounds.Width);
    }

    internal ScrollViewer Scroller => RowsScroller;

    /// <summary>A click anywhere on a row but on its buttons opens it, or
    /// ticks it while selecting.</summary>
    private void OnRowTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control { DataContext: BackupRowViewModel row } line) return;
        if ((e.Source as Visual)?.GetSelfAndVisualAncestors().TakeWhile(v => v != line).Any(v => v is Button) == true) return;
        if (row.List.IsSelecting) row.IsSelected = !row.IsSelected;
        else row.IsOpen = !row.IsOpen;
        e.Handled = true;
    }

    private void OnRowMore(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: BackupRowViewModel row } button || DataContext is not BackupsViewModel backups) return;
        var menu = BackupMenu.ForRow(backups, row);
        button.Flyout = menu;
        menu.ShowAt(button);
    }

    /// <summary>The same menu on a right click, or the keyboard's menu key.</summary>
    private void OnRowContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control { DataContext: BackupRowViewModel row } line || DataContext is not BackupsViewModel backups || row.List.IsSelecting) return;
        BackupMenu.ForRow(backups, row).ShowAt(line, showAtPointer: true);
        e.Handled = true;
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || DataContext is not BackupsViewModel { List: { Search.Length: > 0 } list }) return;
        list.Search = "";
        e.Handled = true;
    }

    internal void FocusSearch()
    {
        if (DataContext is BackupsViewModel { List.IsSelecting: true } backups) backups.List.StopSelectingCommand.Execute(null);
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    /// <summary>Up and Down go to the row above or below, on the same button;
    /// Escape closes the open row or ends the selection.</summary>
    private void OnRowsKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not BackupsViewModel { List: var list } || e.KeyModifiers != KeyModifiers.None) return;
        if (e.Key == Key.Escape && (list.IsSelecting || list.Rows.Any(r => r.IsOpen)))
        {
            if (list.IsSelecting) list.StopSelectingCommand.Execute(null);
            else foreach (var open in list.Rows) open.IsOpen = false;
            e.Handled = true;
            return;
        }
        if (e.Key is not (Key.Up or Key.Down) || e.Source is not Button { DataContext: BackupRowViewModel row } from) return;
        var line = from.GetSelfAndVisualAncestors().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("list-row"));
        var next = list.Rows.IndexOf(row) + (e.Key == Key.Down ? 1 : -1);
        if (line is null || next < 0 || next >= list.Rows.Count) return;
        var place = Stops(line).ToList().IndexOf(from);
        if (LineOf(next) is { } target && Stops(target).ToList() is { Count: > 0 } stops)
        {
            stops[Math.Clamp(place, 0, stops.Count - 1)].Focus(NavigationMethod.Directional);
            target.BringIntoView();
        }
        e.Handled = true;
    }

    // Not only those that can be used now: a row whose Restore files is off
    // keeps the others in place.
    private static IEnumerable<Button> Stops(Visual line) => line.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible);

    /// <summary>Scrolls to a backup's row, opened by the list, and tints it
    /// for a moment.</summary>
    internal async void JumpTo(string backupId)
    {
        if (DataContext is not BackupsViewModel { List: var list } || list.Reveal(backupId) is not { } row) return;
        SyncRows(all: true);
        var index = list.Rows.IndexOf(row);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        if (LineOf(index) is not { } line) return;
        (line.Parent as Control ?? line).BringIntoView(); // its card too, where there is room
        line.Classes.Add("flash");
        await System.Threading.Tasks.Task.Delay(1600);
        line.Classes.Remove("flash");
    }
}
