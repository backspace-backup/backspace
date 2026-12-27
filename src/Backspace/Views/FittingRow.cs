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
    /// <summary>Leaves out the longest version, where another row of the
    /// column has no room for it: "23 Std." doesn't stand beside "vor 1 Std.".</summary>
    public static readonly StyledProperty<bool> IsShortProperty = AvaloniaProperty.Register<FittingRow, bool>(nameof(IsShort));
    public bool IsShort { get => GetValue(IsShortProperty); set => SetValue(IsShortProperty, value); }

    /// <summary>What the longest version takes after the first part.</summary>
    internal double AfterFirst { get; private set; }

    /// <summary>Whether it only has room for a shorter version than the longest.</summary>
    internal bool NeedsShort { get; private set; }
    internal event Action? NeedsShortChanged;

    static FittingRow() => AffectsArrange<FittingRow>(IsShortProperty);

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
        AfterFirst = rest;
        return new Size(Math.Min(first + rest, available.Width), height);
    }

    protected override Size ArrangeOverride(Size size)
    {
        if (Children.Count == 0) return size;
        var first = Children[0].DesiredSize.Width;
        Children[0].Arrange(new Rect(0, 0, Math.Min(first, size.Width), size.Height));
        // Half a pixel: widths are rounded on the way here.
        bool Fits(Control version) => first + version.DesiredSize.Width <= size.Width + 0.5;
        var needsShort = Children.Count > 2 && !Fits(Children[1]) && Children.Skip(2).Any(Fits);
        if (needsShort != NeedsShort) { NeedsShort = needsShort; NeedsShortChanged?.Invoke(); }
        var placed = false;
        for (var i = 1; i < Children.Count; i++)
        {
            var version = Children[i];
            var wanted = version.DesiredSize.Width;
            var fits = !placed && Fits(version) && !(IsShort && i == 1 && Children.Count > 2);
            version.Arrange(fits ? new Rect(first, 0, wanted, size.Height) : new Rect(-10000, 0, wanted, size.Height));
            placed |= fits;
        }
        return size;
    }
}
