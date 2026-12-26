using System;
using Avalonia;
using Avalonia.Controls;

namespace Backspace.Views;

/// <summary>
/// One line whose first part is what matters and whose others are shown only
/// where they fit whole (U445): "Fehlgeschlagen" rather than
/// "Fehlgeschlagen · v…". Alone, the first part ends in an ellipsis when even
/// it has no room; the row's tooltip always says everything.
/// </summary>
public sealed class FittingRow : Panel
{
    public FittingRow() => ClipToBounds = true;

    protected override Size MeasureOverride(Size available)
    {
        double width = 0, height = 0;
        for (var i = 0; i < Children.Count; i++)
        {
            Children[i].Measure(new Size(i == 0 ? available.Width : double.PositiveInfinity, available.Height));
            width += Children[i].DesiredSize.Width;
            height = Math.Max(height, Children[i].DesiredSize.Height);
        }
        return new Size(Math.Min(width, available.Width), height);
    }

    protected override Size ArrangeOverride(Size size)
    {
        double x = 0;
        var room = true;
        for (var i = 0; i < Children.Count; i++)
        {
            var wanted = Children[i].DesiredSize.Width;
            // Half a pixel: widths are rounded on the way here.
            room &= i == 0 || x + wanted <= size.Width + 0.5;
            Children[i].Arrange(room ? new Rect(x, 0, Math.Min(wanted, Math.Max(0, size.Width - x) + 0.5), size.Height) : new Rect(-10000, 0, wanted, size.Height));
            if (room) x += wanted;
        }
        return size;
    }
}
