using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Backspace.ViewModels;

namespace Backspace.Views;

public partial class SourceTreePickerWindow : Window
{
    private readonly SourceTreePickerViewModel _vm;

    public SourceTreePickerWindow() : this(System.Array.Empty<string>()) { }

    public SourceTreePickerWindow(IEnumerable<string> initiallyChecked, IEnumerable<string>? initiallyExcluded = null)
    {
        _vm = new SourceTreePickerViewModel(initiallyChecked, initiallyExcluded);
        DataContext = _vm;
        InitializeComponent();
        // Before the tree handles Space itself (U406).
        SourceTree.AddHandler(KeyDownEvent, OnTreeKeyDown, RoutingStrategies.Tunnel);
        WindowPlacement.Attach(this);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);

    private void OnConfirm(object? sender, RoutedEventArgs e)
    {
        _vm.ConfirmCommand.Execute(null);
        // A folder no rule can leave out: the list stays open, saying so.
        if (_vm.Result is null) return;
        Close(new SourcePick(_vm.Result, _vm.Exclusions));
    }

    /// <summary>Space ticks or unticks the row selected, as in Restore's tree (U406).</summary>
    private void OnTreeKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || sender is not TreeView { SelectedItem: FileSystemNode { IsPlaceholder: false, IsMounted: true } node }) return;
        node.IsChecked = node.IsChecked != true;
        e.Handled = true;
    }

    /// <summary>
    /// Lenient hit-target for tree rows: clicking ANY non-checkbox
    /// part of the row toggles expand/collapse on the bound
    /// <see cref="FileSystemNode"/>. Mirrors Explorer's row behaviour
    /// and saves the user from chasing the small chevron.
    /// </summary>
    private void OnTreeRowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control row || row.DataContext is not FileSystemNode node)
            return;

        // Left-click only — right / middle clicks should keep their
        // platform-native context-menu / new-tab semantics. Found by
        // adversarial self-review per AGENT.md rule 7 before the
        // user reported a right-click-also-expands surprise.
        if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) return;

        // Click on the checkbox? Leave selection semantics alone.
        if (e.Source is Visual src)
        {
            foreach (var ancestor in src.GetSelfAndVisualAncestors())
            {
                if (ancestor is CheckBox) return;
            }
        }

        // Placeholder rows have no children to expand.
        if (node.IsPlaceholder) return;

        node.IsExpanded = !node.IsExpanded;
        e.Handled = true;
    }
}
