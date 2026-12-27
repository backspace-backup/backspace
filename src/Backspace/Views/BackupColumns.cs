using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace Backspace.Views;

/// <summary>
/// The widths the header and every row of the list of backups share (U445,
/// U447): each column gets what its own words need, whatever the backups say
/// and the language. With room to spare all of them breathe, the names and
/// destinations most; without, the longest names and destinations give way
/// first, then the ages, then the longest first words, and a title last.
/// </summary>
public sealed class BackupColumnWidths
{
    internal const int Name = 0, LastRun = 1, Health = 2, Destination = 3, NextRun = 4, Actions = 5, Count = 6;

    // What names and destinations keep before the ages give way, and after.
    private const double NameWell = 190, NameLeast = 120, DestinationWell = 150, DestinationLeast = 96;
    private static readonly double[] Spare = [34, 14, 12, 24, 16, 0];

    /// <summary>What a column needs to say everything; the most any row needed
    /// since the page opened, so a run that starts or ends moves nothing twice.</summary>
    private readonly double[] _whole = new double[Count];
    /// <summary>The same without the ages after the dot.</summary>
    private readonly double[] _least = new double[Count];
    /// <summary>What the titles need: always theirs.</summary>
    private readonly double[] _titles = new double[Count];
    private readonly HashSet<BackupColumns> _lines = new();
    private (double For, double[] Widths)? _known;

    internal void Add(BackupColumns line) => _lines.Add(line);
    internal void Remove(BackupColumns line) => _lines.Remove(line);

    /// <summary>Measures again: the page opened, or other columns show.</summary>
    internal void Reset()
    {
        Array.Clear(_whole);
        Array.Clear(_least);
        Array.Clear(_titles);
        _known = null;
        foreach (var line in _lines) line.InvalidateMeasure();
    }

    internal void Needs(BackupColumns from, int column, double whole, double least)
    {
        // Steps of 4 px: 9h ago becoming 10h ago moves nothing.
        (whole, least) = (Math.Ceiling(whole / 4) * 4, Math.Ceiling(least / 4) * 4);
        var title = from.IsTitles ? whole : 0;
        if (whole <= _whole[column] && least <= _least[column] && title <= _titles[column]) return;
        _titles[column] = Math.Max(_titles[column], title);
        _whole[column] = Math.Max(_whole[column], whole);
        _least[column] = Math.Max(_least[column], least);
        _known = null;
        foreach (var line in _lines) if (!ReferenceEquals(line, from)) line.InvalidateMeasure();
    }

    /// <summary>The least that shows every column without cutting a title or
    /// a row's first words.</summary>
    internal double Needed => Enumerable.Range(0, Count).Sum(c => Floor(c, _whole, _least, _titles, NameLeast, DestinationLeast));

    /// <summary>What each column needs, for the tests.</summary>
    internal IReadOnlyList<double> Whole => _whole;

    private static double Floor(int c, IReadOnlyList<double> whole, IReadOnlyList<double> least, IReadOnlyList<double>? titles, double name, double destination)
        => Math.Min(whole[c], Math.Max(titles?[c] ?? 0, c == Name ? name : c == Destination ? destination : least[c]));

    internal double[] For(double width)
    {
        if (_known is { } known && known.For == width) return known.Widths;
        var widths = Share(width, _whole, _least, _titles);
        _known = (width, widths);
        return widths;
    }

    /// <summary>Shares a width out; public to its tests.</summary>
    internal static double[] Share(double width, IReadOnlyList<double> whole, IReadOnlyList<double> least, IReadOnlyList<double>? titles = null)
    {
        var widths = whole.ToArray();
        var spare = width - widths.Sum();
        if (spare >= 0)
        {
            var parts = Enumerable.Range(0, Count).Sum(i => widths[i] > 0 ? Spare[i] : 0);
            for (var i = 0; i < Count && parts > 0; i++) if (widths[i] > 0) widths[i] += spare * Spare[i] / parts;
            return widths;
        }
        var missing = -spare;
        void Give(IReadOnlyList<double> least, double name, double destination, params int[] columns)
        {
            // The longest first, down to the next longest: a short one keeps all its words.
            while (missing > 0.01)
            {
                double Over(int c) => widths[c] - Floor(c, whole, least, titles, name, destination);
                var over = columns.Where(c => Over(c) > 0.01).ToList();
                if (over.Count == 0) return;
                var most = over.Max(Over);
                var top = over.Where(c => Over(c) > most - 0.01).ToList();
                var next = over.Except(top).Select(Over).DefaultIfEmpty(0).Max();
                var each = Math.Min(most - next, missing / top.Count);
                foreach (var c in top) { widths[c] -= each; missing -= each; }
            }
        }
        Give(least, NameWell, DestinationWell, Name, Destination);
        foreach (var column in new[] { NextRun, Health, LastRun }) Give(least, 0, 0, column);
        Give(least, NameLeast, DestinationLeast, Name, Destination);
        // A long sentence in a small window ends in "…", before any title does.
        Give(new double[Count], NameLeast, DestinationLeast, LastRun, Health, NextRun);
        // Not even that: every column but the buttons gives a part.
        if (missing > 0.01)
        {
            var rest = widths.Take(Actions).Sum();
            for (var i = 0; i < Actions && rest > 0; i++) widths[i] = Math.Max(0, widths[i] - missing * widths[i] / rest);
        }
        return widths;
    }
}

/// <summary>
/// One line of the list of backups (U445): its header, or a row, in the widths
/// they share. In a small window the columns that can wait (health,
/// destination) leave the row; the card a row opens still has them.
/// </summary>
public sealed class BackupColumns : Panel
{
    public static readonly StyledProperty<BackupColumnWidths?> WidthsProperty = AvaloniaProperty.Register<BackupColumns, BackupColumnWidths?>(nameof(Widths));
    public BackupColumnWidths? Widths { get => GetValue(WidthsProperty); set => SetValue(WidthsProperty, value); }

    /// <summary>The line of the titles, which are never cut.</summary>
    public bool IsTitles { get; set; }

    private bool _attached;
    private INotifyPropertyChanged? _row;

    public BackupColumns() => ClipToBounds = true;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WidthsProperty)
        {
            (change.OldValue as BackupColumnWidths)?.Remove(this);
            if (_attached) Widths?.Add(this);
            InvalidateMeasure();
        }
        else if (change.Property == DataContextProperty && _attached) Follow(DataContext as INotifyPropertyChanged);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        Widths?.Add(this);
        Follow(DataContext as INotifyPropertyChanged);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        Widths?.Remove(this);
        Follow(null);
        base.OnDetachedFromVisualTree(e);
    }

    // A longer text in a cell that is already full keeps the cell's size, so
    // the layout alone would not ask again.
    private void Follow(INotifyPropertyChanged? row)
    {
        if (_row is not null) _row.PropertyChanged -= OnRowChanged;
        _row = row as ViewModels.BackupRowViewModel;
        if (_row is not null) _row.PropertyChanged += OnRowChanged;
        InvalidateMeasure();
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e) => InvalidateMeasure();

    protected override Size MeasureOverride(Size available)
    {
        if (Widths is not { } shared) return default;
        var width = double.IsInfinity(available.Width) ? 900 : available.Width;
        var reading = _row is ViewModels.BackupRowViewModel { Card.RowIsReading: true };
        for (var i = 0; i < Children.Count && i < BackupColumnWidths.Count; i++)
        {
            if (!Children[i].IsVisible) continue;
            Children[i].Measure(new Size(double.PositiveInfinity, available.Height));
            // What a row says while its history is read ("Reading its history…")
            // is gone in a moment: a column that grew for it stayed too wide.
            if (reading && i is BackupColumnWidths.LastRun or BackupColumnWidths.Health) continue;
            var whole = Children[i].DesiredSize.Width;
            var after = Children[i] as FittingRow ?? (Children[i] as Panel)?.Children.OfType<FittingRow>().FirstOrDefault();
            shared.Needs(this, i, whole, whole - (after?.AfterFirst ?? 0));
        }
        var widths = shared.For(width);
        var height = 0d;
        for (var i = 0; i < Children.Count; i++)
        {
            Children[i].Measure(new Size(i < widths.Length ? widths[i] : 0, available.Height));
            height = Math.Max(height, Children[i].DesiredSize.Height);
            // Measured twice from here, its parts don't hear that they must be
            // placed again: "Running" kept the room of a shorter word.
            foreach (var part in Children[i].GetVisualDescendants().OfType<Avalonia.Layout.Layoutable>()) part.InvalidateArrange();
        }
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size size)
    {
        var widths = Widths?.For(size.Width);
        var x = 0d;
        for (var i = 0; i < Children.Count; i++)
        {
            var width = widths is not null && i < widths.Length ? widths[i] : 0;
            Children[i].Arrange(new Rect(x, 0, width, size.Height));
            x += width;
        }
        return size;
    }
}
