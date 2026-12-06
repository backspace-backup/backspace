using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Backspace.ViewModels;

namespace Backspace.Views;

public partial class RunChangesWindow : Window
{
    /// <summary>The least of the path kept beside the button before the summary
    /// moves below them.</summary>
    private const double PathRoom = 80;

    public RunChangesWindow()
    {
        InitializeComponent();
        KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Escape) { e.Handled = true; Close(); }
            else if (e.Key == Avalonia.Input.Key.Back && DataContext is RunChangesViewModel vm) { e.Handled = true; vm.UpCommand.Execute(null); }
        };
        var map = this.FindControl<ChangeTreemap>("Map")!;
        map.Opened += node => (DataContext as RunChangesViewModel)?.Open(node);
        map.Hovered += node => (DataContext as RunChangesViewModel)?.Hover(node);
        Closed += (_, _) => (DataContext as RunChangesViewModel)?.Dispose();
        this.FindControl<Grid>("Header")!.LayoutUpdated += (_, _) => PlaceSummary();
    }

    /// <summary>U331: when the path, its button and the summary don't fit on
    /// one line, the summary goes below them. With wider letters (Linux's), the
    /// summary covered "Exclude this folder" in a narrow window.</summary>
    private void PlaceSummary()
    {
        var header = this.FindControl<Grid>("Header")!;
        var summary = this.FindControl<TextBlock>("ChangeSummary")!;
        if (header.Bounds.Width <= 0) return;
        var text = new FormattedText(summary.Text ?? "", CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(summary.FontFamily, summary.FontStyle, summary.FontWeight), summary.FontSize, null).Width;
        // Natural widths: a horizontal row measures its items unconstrained
        // (the row itself is only given what is left).
        var actions = this.FindControl<StackPanel>("HeaderActions")!;
        double buttons = actions.Margin.Left, shown = 0;
        foreach (var item in actions.Children)
            if (item.IsVisible) { buttons += item.DesiredSize.Width; shown++; }
        if (shown > 1) buttons += actions.Spacing * (shown - 1);
        var needed = this.FindControl<Button>("UpButton")!.DesiredSize.Width + 10 + 16 + buttons + PathRoom + text;
        var below = needed > header.Bounds.Width;
        if (Grid.GetRow(summary) == (below ? 1 : 0)) return;
        Grid.SetRow(summary, below ? 1 : 0);
        Grid.SetColumn(summary, below ? 0 : 3);
        Grid.SetColumnSpan(summary, below ? 4 : 1);
        summary.Margin = below ? new Thickness(0, 8, 0, 0) : default;
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
