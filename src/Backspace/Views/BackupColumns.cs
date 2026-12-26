using System;
using Avalonia;
using Avalonia.Controls;

namespace Backspace.Views;

/// <summary>
/// The columns of the list of backups (U445): its header and every row share
/// these widths, each a part of the width there is. In a small window the
/// columns that can wait (health, destination) leave the row, and the others
/// share their room; the card a row opens still has them.
/// </summary>
public sealed class BackupColumns : Panel
{
    // Backup, last backup, health, destination, next run, actions.
    private static readonly double[] Wide = [19.5, 18.5, 16, 15.5, 17.5, 13];
    private static readonly double[] Narrow = [29, 27, 0, 0, 28, 16];

    public static readonly StyledProperty<bool> IsNarrowProperty = AvaloniaProperty.Register<BackupColumns, bool>(nameof(IsNarrow));
    public bool IsNarrow { get => GetValue(IsNarrowProperty); set => SetValue(IsNarrowProperty, value); }

    static BackupColumns() => AffectsMeasure<BackupColumns>(IsNarrowProperty);

    public BackupColumns() => ClipToBounds = true;

    // Beyond this width the names get the most of what is added, the buttons none.
    private const double Usual = 1000;
    private static readonly double[] Beyond = [36, 14, 14, 20, 16, 0];

    private double WidthOf(int column, double all)
    {
        var parts = IsNarrow ? Narrow : Wide;
        if (column >= parts.Length) return 0;
        var usual = Math.Min(all, Usual);
        return (usual * parts[column] + (all - usual) * Beyond[column]) / 100;
    }

    protected override Size MeasureOverride(Size available)
    {
        var width = double.IsInfinity(available.Width) ? 900 : available.Width;
        var height = 0d;
        for (var i = 0; i < Children.Count; i++)
        {
            Children[i].Measure(new Size(WidthOf(i, width), available.Height));
            height = Math.Max(height, Children[i].DesiredSize.Height);
        }
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size size)
    {
        var x = 0d;
        for (var i = 0; i < Children.Count; i++)
        {
            var width = WidthOf(i, size.Width);
            Children[i].Arrange(new Rect(x, 0, width, size.Height));
            x += width;
        }
        return size;
    }
}
