using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.VisualTree;
using Backspace.ViewModels;

namespace Backspace.Views;

/// <summary>What a column title of the backups list opens (U449).</summary>
public partial class BackupColumnMenu : UserControl
{
    public BackupColumnMenu()
    {
        InitializeComponent();
        KeyDown += OnMenuKeyDown;
    }

    /// <summary>Closes the menu it is in; set by the list that opens it.</summary>
    internal System.Action? Close { get; set; }

    /// <summary>As tall as fits under its title, which stays in view: longer
    /// menus scroll.</summary>
    internal void FitIn(double height) => Choices.MaxHeight = System.Math.Clamp(height - 48, 150, 470);

    internal void FocusFirst(NavigationMethod method)
    {
        if (!SearchBox.IsVisible) { SortFirst.Focus(method); return; }
        SearchBox.Focus(method);
        SearchBox.SelectAll();
    }

    /// <summary>Nothing left to clear turns the button off: the keyboard
    /// stays in the menu, so that Escape still closes it.</summary>
    private void OnClear(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => FocusFirst(NavigationMethod.Unspecified);

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not BackupColumnHeader { List: var list }) return;
        // Enter is done; Escape first empties the search, then closes.
        if (e.Key == Key.Enter) { Close?.Invoke(); e.Handled = true; }
        else if (e.Key == Key.Escape && list.Search.Length > 0) { list.Search = ""; e.Handled = true; }
    }

    /// <summary>Up and Down go through the choices, as in any menu.</summary>
    private void OnMenuKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Up or Key.Down)) return;
        var stops = this.GetVisualDescendants().OfType<Control>().Where(c => c is TextBox or ToggleButton && c.IsEffectivelyVisible && c.IsEffectivelyEnabled).ToList();
        var at = stops.FindIndex(c => c.IsKeyboardFocusWithin);
        var next = at + (e.Key == Key.Down ? 1 : -1);
        if (at >= 0 && next >= 0 && next < stops.Count) { stops[next].Focus(NavigationMethod.Directional); stops[next].BringIntoView(); }
        e.Handled = true;
    }
}
