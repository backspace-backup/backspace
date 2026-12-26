using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;

namespace Backspace.Views;

/// <summary>
/// One line in two parts (U445): what matters, then the longest version of the
/// rest that fits whole, or none: "Fehler · vor 1 Std.", "Fehler · 1 Std.",
/// "Fehler", never "Fehler · v…". The children are the first part, then the
/// versions of the second, the longest first. Alone, the first part ends in an
/// ellipsis when even it has no room; the row's tooltip always says everything.
/// </summary>
public sealed class FittingRow : Panel
{
    public FittingRow() => ClipToBounds = true;

    protected override Size MeasureOverride(Size available)
    {
        double first = 0, rest = 0, height = 0;
        for (var i = 0; i < Children.Count; i++)
        {
            Children[i].Measure(new Size(i == 0 ? available.Width : double.PositiveInfinity, available.Height));
            if (i == 0) first = Children[i].DesiredSize.Width;
            else rest = Math.Max(rest, Children[i].DesiredSize.Width);
            height = Math.Max(height, Children[i].DesiredSize.Height);
        }
        return new Size(Math.Min(first + rest, available.Width), height);
    }

    protected override Size ArrangeOverride(Size size)
    {
        if (Children.Count == 0) return size;
        var first = Children[0].DesiredSize.Width;
        Children[0].Arrange(new Rect(0, 0, Math.Min(first, size.Width), size.Height));
        var placed = false;
        foreach (var version in Children.Skip(1))
        {
            var wanted = version.DesiredSize.Width;
            // Half a pixel: widths are rounded on the way here.
            var fits = !placed && first + wanted <= size.Width + 0.5;
            version.Arrange(fits ? new Rect(first, 0, wanted, size.Height) : new Rect(-10000, 0, wanted, size.Height));
            placed |= fits;
        }
        return size;
    }
}
