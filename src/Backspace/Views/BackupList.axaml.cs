using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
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
    /// <summary>Below this width the health and destination columns leave; also
    /// above it, where what the backups say needs more (U447).</summary>
    internal const double NarrowBelow = 720;
    private double _wideNeeds;

    public static readonly StyledProperty<bool> IsNarrowProperty = AvaloniaProperty.Register<BackupList, bool>(nameof(IsNarrow));
    public bool IsNarrow { get => GetValue(IsNarrowProperty); private set => SetValue(IsNarrowProperty, value); }

    /// <summary>What each column needs, shared by the titles and the rows (U447).</summary>
    public BackupColumnWidths Widths { get; } = new();

    public BackupList()
    {
        InitializeComponent();
        SizeChanged += (_, e) =>
        {
            SetNarrow(e.NewSize.Width < Math.Max(NarrowBelow, _wideNeeds));
            Stack();
        };
        // Before the page is drawn: the rows have said what they need.
        Header.LayoutUpdated += (_, _) =>
        {
            if (IsNarrow || Bounds.Width <= 0 || Widths.Needed <= Bounds.Width) return;
            _wideNeeds = Widths.Needed;
            SetNarrow(true);
        };
        AddHandler(GotFocusEvent, (_, e) =>
        {
            if (LineAround(e.Source as Visual) is not { } line) return;
            MakeTabStop(line);
            if (e.Source is not Button button) return;
            (_focused, _focusedBy) = (button, e.NavigationMethod);
            if (!_goingUpOrDown) _place = Stops(line).ToList().IndexOf(button);
        });
        // The counts come and go, and their words are longer in some languages.
        CountsList.LayoutUpdated += (_, _) => Stack();
        // Only while on the page: the list outlives this view, which is made
        // again each time Backups is opened.
        DataContextChanged += (_, _) => { if (_attached) Follow((DataContext as BackupsViewModel)?.List); };
        AttachedToVisualTree += (_, _) => { _attached = true; Follow((DataContext as BackupsViewModel)?.List); };
        DetachedFromVisualTree += (_, _) => { _attached = false; Follow(null); };
    }

    private void SetNarrow(bool narrow)
    {
        if (narrow == IsNarrow) return;
        IsNarrow = narrow;
        Widths.Reset();
        if (_list is not null) _list.IsNarrow = narrow;
        Classes.Set("narrow", narrow);
        Stack();
    }

    // ---- rows ----

    // A row costs far more to make than to move, and searching or sorting fifty
    // of them made them all again (U445). So each is made once and kept while
    // the list shows: out of sight when filtered out, moved when sorted.
    private BackupListViewModel? _list;
    private bool _attached;
    private readonly Dictionary<BackupRowViewModel, Control> _made = new();
    private bool _syncQueued;
    /// <summary>Rows made before the first are shown: more than fit a usual
    /// window. The others follow a few at a time.</summary>
    private const int AtOnce = 20, Then = 5;

    private void Follow(BackupListViewModel? list)
    {
        if (ReferenceEquals(list, _list)) return;
        if (_list is not null)
        {
            _list.Rows.CollectionChanged -= OnRowsChanged;
            _list.RowOpening -= OnRowOpening;
            _list.PropertyChanged -= OnListChanged;
        }
        _list = list;
        Widths.Reset();
        _wideNeeds = 0;
        if (_list is not null)
        {
            _list.OnOpened();
            _list.Rows.CollectionChanged += OnRowsChanged;
            _list.RowOpening += OnRowOpening;
            _list.PropertyChanged += OnListChanged;
            _list.IsNarrow = IsNarrow;
        }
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
                if (LineIn(control) is { } made)
                {
                    KeyboardNavigation.SetTabNavigation(made, KeyboardNavigationMode.None);
                    foreach (var button in made.GetVisualDescendants().OfType<Button>()) button.PropertyChanged += OnButtonChanged;
                    foreach (var text in made.GetVisualDescendants().OfType<FittingRow>()) text.NeedsShortChanged += QueueAges;
                }
                RowsList.Children.Insert(place, control);
            }
            else if (RowsList.Children.IndexOf(control) is var at && at != place) RowsList.Children.Move(at, place);
            place++;
        }
        QueueAges();
        // The Tab key stops at one row; the arrows go to the others.
        if (_tabStop is null || !_tabStop.IsEffectivelyVisible || !RowsList.IsVisualAncestorOf(_tabStop))
            foreach (var row in rows)
                if (_made.TryGetValue(row, out var control) && LineIn(control) is { } line) { MakeTabStop(line); break; }
    }

    // ---- opening a row ----

    /// <summary>The row stays under the pointer when the card open above it
    /// closes, then its own card comes into view.</summary>
    private void OnRowOpening(BackupRowViewModel row)
    {
        if (!_made.TryGetValue(row, out var control)) return;
        var before = control.TranslatePoint(default, RowsScroller)?.Y;
        Dispatcher.UIThread.Post(() =>
        {
            if (!row.IsOpen) return;
            RowsList.UpdateLayout();
            if (before is { } y && control.TranslatePoint(default, RowsScroller) is { } now)
                RowsScroller.Offset = RowsScroller.Offset.WithY(Math.Max(0, RowsScroller.Offset.Y + now.Y - y));
            RowsScroller.UpdateLayout();
            // Its end, but never at the cost of the row itself.
            if (control.TranslatePoint(default, RowsScroller) is not { } top) return;
            var below = top.Y + control.Bounds.Height - RowsScroller.Viewport.Height;
            var move = top.Y < 0 ? top.Y : below > 0 ? Math.Min(below, top.Y) : 0;
            if (move != 0) RowsScroller.Offset = RowsScroller.Offset.WithY(Math.Max(0, RowsScroller.Offset.Y + move));
        }, DispatcherPriority.Send);
    }

    // ---- the keyboard ----

    private Border? _tabStop;
    private Button? _focused;
    private NavigationMethod _focusedBy;
    /// <summary>The button Up and Down keep to, also past rows where it is off.</summary>
    private int _place;
    private bool _goingUpOrDown;

    /// <summary>Focuses a row's button at a place, or the nearest one that can
    /// be used now, the one before it first.</summary>
    private static bool FocusAt(Visual line, int place, NavigationMethod method)
    {
        var stops = Stops(line).ToList();
        foreach (var stop in stops.Select((b, i) => (Button: b, Away: Math.Abs(i - place) * 2 + (i > place ? 1 : 0))).OrderBy(x => x.Away))
            if (stop.Button.IsEffectivelyEnabled && stop.Button.Focus(method)) return true;
        return false;
    }

    /// <summary>Run now makes way for Stop, and back when the run ends: the
    /// focus goes on to the one that takes its place.</summary>
    private void OnButtonChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != IsVisibleProperty || sender is not Button { IsVisible: false } gone || !ReferenceEquals(gone, _focused) || _list?.IsSelecting == true) return;
        var (place, method) = (_place, _focusedBy);
        Dispatcher.UIThread.Post(() =>
        {
            // Unless you went elsewhere meanwhile.
            if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is Visual now and not TopLevel && !ReferenceEquals(now, gone)) return;
            if (LineAround(gone) is { IsEffectivelyVisible: true } line) FocusAt(line, place, method);
        }, DispatcherPriority.Loaded);
    }

    private void MakeTabStop(Border line)
    {
        if (ReferenceEquals(_tabStop, line)) return;
        if (_tabStop is not null) KeyboardNavigation.SetTabNavigation(_tabStop, KeyboardNavigationMode.None);
        _tabStop = line;
        KeyboardNavigation.SetTabNavigation(line, KeyboardNavigationMode.Continue);
    }

    private static Border? LineIn(Control row) => row.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("list-row"));
    private static Border? LineAround(Visual? within) => within?.GetSelfAndVisualAncestors().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("list-row"));

    /// <summary>The focus follows the buttons that come and go with selecting.</summary>
    private void OnListChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BackupListViewModel.HasFilters)) Stack();
        if (e.PropertyName != nameof(BackupListViewModel.IsSelecting) || !IsVisible) return;
        var within = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is Visual focused && this.IsVisualAncestorOf(focused);
        if (!within) return;
        var selecting = _list?.IsSelecting == true;
        Dispatcher.UIThread.Post(() =>
        {
            if (selecting && _tabStop is { } line) Stops(line).FirstOrDefault()?.Focus();
            else if (!selecting) SelectButton.Focus();
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Escape, anywhere on the page: ends selecting, or closes the open row.</summary>
    internal bool OnEscape()
    {
        if (_list is not { } list) return false;
        if (list.IsSelecting) { list.StopSelectingCommand.Execute(null); return true; }
        if (list.Rows.FirstOrDefault(r => r.IsOpen) is not { } open) return false;
        open.IsOpen = false;
        return true;
    }

    private void OnSelectAll(object? sender, RoutedEventArgs e)
    {
        if (_list is not { } list) return;
        list.SelectAllShownCommand.Execute(null);
        // The click changed the box itself, whatever is selected now.
        SelectAllBox.SetCurrentValue(Avalonia.Controls.Primitives.ToggleButton.IsCheckedProperty, list.AreAllSelected);
    }

    /// <summary>The button leaves with the filters it cleared.</summary>
    private void OnClearFilters(object? sender, RoutedEventArgs e) => SelectButton.Focus();

    // ---- the column titles ----

    private void OnColumnTitle(object? sender, RoutedEventArgs e)
    {
        if (sender is Button title) OpenColumn(title, NavigationMethod.Unspecified);
    }

    /// <summary>The open menu, for its tests and the search's shortcut.</summary>
    internal BackupColumnMenu? OpenMenu { get; private set; }

    private void OpenColumn(Button title, NavigationMethod method)
    {
        if (title.Content is not BackupColumnHeader header) return;
        var menu = new BackupColumnMenu { DataContext = header };
        var flyout = new Flyout { Content = menu, Placement = PlacementMode.BottomEdgeAlignedLeft, VerticalOffset = 4, FlyoutPresenterClasses = { "column-menu" } };
        // The search opens beside the names, not over what it finds.
        if (header.HasSearch) (flyout.Placement, flyout.VerticalOffset, flyout.HorizontalOffset) = (PlacementMode.RightEdgeAlignedTop, 0, Math.Max(4, Header.Children[1].Bounds.X - title.Bounds.Right));
        if (TopLevel.GetTopLevel(this) is { } window && title.TranslatePoint(new Point(0, header.HasSearch ? 0 : title.Bounds.Height), window) is { } top)
            menu.FitIn(window.ClientSize.Height - top.Y - 14);
        menu.Close = flyout.Hide;
        flyout.Opened += (_, _) => { OpenMenu = menu; title.Classes.Add("opened"); menu.FocusFirst(method); };
        flyout.Closed += (_, _) =>
        {
            if (ReferenceEquals(OpenMenu, menu)) OpenMenu = null;
            title.Classes.Remove("opened");
            title.Focus(); // not the row or button that had it before
        };
        flyout.ShowAt(title);
    }

    private Border? LineOf(int index) => _list is { } list && index >= 0 && index < list.Rows.Count && _made.TryGetValue(list.Rows[index], out var row)
        ? row.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("list-row")) : null;

    private const double CountsLine = 38;

    /// <summary>The counts and Select share one line (U448). Where their words
    /// don't fit, Select is its icon, then Running and Queued are theirs.
    /// Every count's room is kept, shown or not: a run that starts moves
    /// nothing.</summary>
    private void Stack()
    {
        if (CountsList.ItemsPanelRoot is null || Bounds.Width <= 0 || _list is not { } list) return;
        var toolIcons = WidthOfCounts(list, 0) + WidthOfTools(list, icons: false) > Bounds.Width;
        var room = Bounds.Width - WidthOfTools(list, toolIcons);
        var icons = Enumerable.Range(0, 3).FirstOrDefault(i => WidthOfCounts(list, i) <= room, 2);
        Classes.Set("tool-icons", toolIcons);
        Classes.Set("icons", icons >= 1);
        Classes.Set("more-icons", icons >= 2);
        var lines = WidthOfCounts(list, 2) > room ? 2 : 1;
        if (CountsList.MinHeight != lines * CountsLine) CountsList.MinHeight = lines * CountsLine;
    }

    private double WidthOfTools(BackupListViewModel list, bool icons)
    {
        double Of(string key) => icons ? 32 : Math.Ceiling(TextWidth(Backspace.Localization.Tr.Get(key), 12.5, Avalonia.Media.FontWeight.SemiBold)) + 30;
        return 8 + Of("BackupList_Select") + (list.HasFilters ? 6 + Of("BackupList_ClearFilters") : 0);
    }

    private readonly Dictionary<(string, double, Avalonia.Media.FontWeight), double> _textWidths = new();
    private double TextWidth(string text, double size, Avalonia.Media.FontWeight weight)
    {
        if (_textWidths.TryGetValue((text, size, weight), out var known)) return known;
        var probe = new TextBlock { Text = text, FontSize = size, FontWeight = weight, FontFamily = FontFamily };
        if (this.TryFindResource("BS.Font.Body", ActualThemeVariant, out var font) && font is Avalonia.Media.FontFamily body) probe.FontFamily = body;
        probe.Measure(Size.Infinity);
        return _textWidths[(text, size, weight)] = probe.DesiredSize.Width;
    }

    private readonly Dictionary<int, (string Of, double Width)> _countsWidth = new();

    /// <param name="icons">0 for words, 1 with Running and Queued as icons,
    /// 2 also Not run yet.</param>
    private double WidthOfCounts(BackupListViewModel list, int icons)
    {
        // Those there are, and those a run brings. Only how many digits each
        // has matters, and that rarely changes.
        var texts = list.Counts.Where(c => c.OfAll > 0 || c.IconFrom == 1).Select(c => (Label: icons >= c.IconFrom ? "" : c.Label, Digits: new string('8', c.OfAll.ToString(System.Globalization.CultureInfo.CurrentCulture).Length))).ToList();
        var of = IsNarrow + string.Join("|", texts);
        if (_countsWidth.TryGetValue(icons, out var known) && known.Of == of) return known.Width;
        double Wide(string text, Avalonia.Media.FontWeight weight) => Math.Ceiling(TextWidth(text, IsNarrow ? 12 : 12.5, weight));
        var width = 0d;
        for (var i = 0; i < texts.Count; i++)
            width += (texts[i].Label.Length == 0 ? 13 : Wide(texts[i].Label, Avalonia.Media.FontWeight.SemiBold)) + Wide(texts[i].Digits, Avalonia.Media.FontWeight.Bold)
                + 4 + 2 * 7 + 4 + 2; // between, padding, ring rounded up, margin
        _countsWidth[icons] = (of, width);
        return width;
    }

    // ---- ages, short in a whole column when one row needs it ----

    public static readonly StyledProperty<bool> IsLastRunShortProperty = AvaloniaProperty.Register<BackupList, bool>(nameof(IsLastRunShort));
    public bool IsLastRunShort { get => GetValue(IsLastRunShortProperty); private set => SetValue(IsLastRunShortProperty, value); }
    public static readonly StyledProperty<bool> IsHealthShortProperty = AvaloniaProperty.Register<BackupList, bool>(nameof(IsHealthShort));
    public bool IsHealthShort { get => GetValue(IsHealthShortProperty); private set => SetValue(IsHealthShortProperty, value); }
    private bool _agesQueued;

    private void QueueAges()
    {
        if (_agesQueued) return;
        _agesQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _agesQueued = false;
            var shown = _made.Values.Where(c => c.IsVisible).SelectMany(c => c.GetVisualDescendants().OfType<FittingRow>()).Where(f => f.NeedsShort).ToList();
            IsLastRunShort = shown.Any(f => f.Classes.Contains("last-run"));
            IsHealthShort = shown.Any(f => f.Classes.Contains("health"));
        }, DispatcherPriority.Loaded);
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
        menu.Placement = PlacementMode.BottomEdgeAlignedRight;
        Mark(menu, LineAround(button));
        button.Flyout = menu;
        menu.ShowAt(button);
    }

    /// <summary>The same menu on a right click, or the keyboard's menu key.</summary>
    private void OnRowContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control { DataContext: BackupRowViewModel row } line || DataContext is not BackupsViewModel backups || row.List.IsSelecting) return;
        var menu = BackupMenu.ForRow(backups, row, withButtons: true);
        Mark(menu, line as Border);
        menu.ShowAt(line, showAtPointer: true);
        e.Handled = true;
    }

    /// <summary>The row stays tinted while its menu is open: which backup it
    /// is about.</summary>
    private static void Mark(MenuFlyout menu, Border? line)
    {
        line?.Classes.Add("menu");
        menu.Closed += (_, _) => line?.Classes.Remove("menu");
    }

    internal void FocusSearch()
    {
        if (OpenMenu is { DataContext: BackupColumnHeader { HasSearch: true } } menu) menu.FocusFirst(NavigationMethod.Unspecified);
        else if (Header.Children[0] is Button name) OpenColumn(name, NavigationMethod.Unspecified);
    }

    /// <summary>Up and Down go to the row above or below, on the same button,
    /// Home and End to the first and last row, Left and Right along the row.</summary>
    private void OnRowsKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not BackupsViewModel { List: var list } || e.KeyModifiers != KeyModifiers.None) return;
        if (e.Key is not (Key.Up or Key.Down or Key.Home or Key.End or Key.Left or Key.Right) || e.Source is not Button { DataContext: BackupRowViewModel row } from) return;
        var line = LineAround(from);
        if (line is null) return; // a button of the open card
        var here = Stops(line).ToList();
        var place = here.IndexOf(from);
        if (e.Key is Key.Left or Key.Right)
        {
            // Past those that are off now.
            var step = e.Key == Key.Right ? 1 : -1;
            for (var i = place + step; i >= 0 && i < here.Count; i += step)
                if (here[i].Focus(NavigationMethod.Directional)) break;
            e.Handled = true;
            return;
        }
        var next = e.Key switch { Key.Home => 0, Key.End => list.Rows.Count - 1, Key.Down => list.Rows.IndexOf(row) + 1, _ => list.Rows.IndexOf(row) - 1 };
        if (next < 0 || next >= list.Rows.Count) return;
        if (LineOf(next) is { } target)
        {
            _goingUpOrDown = true;
            try { FocusAt(target, _place, NavigationMethod.Directional); }
            finally { _goingUpOrDown = false; }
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
