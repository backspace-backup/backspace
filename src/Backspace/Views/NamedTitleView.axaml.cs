using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Backspace.Views;

public partial class NamedTitleView : UserControl
{
    public NamedTitleView() => InitializeComponent();

    /// <summary>How far down the name starts, so that it stands on the same
    /// line of text as the words around it (U437). Measured, not fixed: the
    /// name's font is each system's own.</summary>
    protected override Size MeasureOverride(Size availableSize)
    {
        var size = base.MeasureOverride(availableSize);
        var words = Before.IsVisible ? Before : After;
        if (!words.IsVisible || !NamePill.IsVisible) return size;
        var above = NamePill.BorderThickness.Top + NamePill.Padding.Top;
        var top = LayoutHelper.RoundLayoutValue(Math.Max(0, words.TextLayout.Baseline - above - BackupName.TextLayout.Baseline), LayoutHelper.GetLayoutScale(this));
        var margin = NamePill.Margin;
        if (Math.Abs(margin.Top - top) < 0.01) return size;
        NamePill.Margin = new Thickness(margin.Left, top, margin.Right, margin.Bottom);
        return base.MeasureOverride(availableSize);
    }
}
