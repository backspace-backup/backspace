using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Backspace.ViewModels;
using Backspace.Localization;

namespace Backspace.Views;

public partial class RestoreView : UserControl
{
    public RestoreView()
    {
        InitializeComponent();

        // The restore-target radios bind One-Way and write to the VM
        // only through these check-only handlers. Two-way bindings on
        // same-group radios ping-ponged forever under Avalonia's
        // RadioButtonGroupManager while templates applied (each uncheck
        // wrote back to the source, which re-flipped the sibling): the
        // layout pass never converged and the suite hung at 100% CPU.
        // This graph cannot cycle: bindings never write the source, the
        // handlers ignore unchecks, and the VM setter no-ops on equal
        // values.
        TargetOriginalRadio.IsCheckedChanged += (_, _) =>
        {
            if (TargetOriginalRadio.IsChecked == true &&
                DataContext is RestoreViewModel vm)
                vm.TargetOriginalSource = true;
        };
        TargetDifferentRadio.IsCheckedChanged += (_, _) =>
        {
            if (TargetDifferentRadio.IsChecked == true &&
                DataContext is RestoreViewModel vm)
                vm.TargetOriginalSource = false;
        };
        // The right-click entry's choices (U351), the same one-way way.
        void Place(RadioButton radio, ItemPlacementChoice choice) => radio.IsCheckedChanged += (_, _) =>
        {
            if (radio.IsChecked == true && DataContext is RestoreViewModel { ItemVersions: { } item }) item.Choice = choice;
        };
        Place(ItemBesideRadio, ItemPlacementChoice.Beside);
        Place(ItemReplaceRadio, ItemPlacementChoice.Replace);
        Place(ItemElsewhereRadio, ItemPlacementChoice.Elsewhere);
        ItemBrowseButton.Click += async (_, _) =>
        {
            if (DataContext is not RestoreViewModel { ItemVersions: { } item } || TopLevel.GetTopLevel(this) is not { } top) return;
            var picks = await top.StorageProvider.OpenFolderPickerAsync(new Avalonia.Platform.Storage.FolderPickerOpenOptions
            {
                Title = Tr.Get("Code_RestoreView_ChooseWhereItGoes"),
                AllowMultiple = false,
            });
            if (picks.Count > 0 && Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(picks[0]) is { Length: > 0 } folder)
                item.OtherFolder = folder;
        };
        // The item the tree opens on (a search's result shown in its
        // folder, a right-click's item) comes into view (U405).
        FileList.SelectionChanged += (_, _) =>
        {
            if (FileList.SelectedItem is { } row) FileList.ScrollIntoView(row);
        };
    }

    /// <summary>A double click on a folder opens or closes it.</summary>
    private void OnTreeRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: RestoreTreeRow { CanExpand: true } row })
        {
            row.ToggleExpandCommand.Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>The tree by keyboard, as in a file manager: Right opens the
    /// folder (or goes into it), Left closes it (or goes to its folder),
    /// Space ticks or unticks.</summary>
    private void OnTreeKeyDown(object? sender, KeyEventArgs e)
    {
        // The tree, or the search's tree (U405).
        if (sender is not ListBox { SelectedItem: RestoreTreeRow row, ItemsSource: IList<RestoreTreeRow> rows } list) return;
        switch (e.Key)
        {
            case Key.Right when row.CanExpand:
                if (!row.IsExpanded) row.ToggleExpandCommand.Execute(null);
                else if (rows.IndexOf(row) is var at and >= 0 && at + 1 < rows.Count && rows[at + 1].Depth > row.Depth)
                    list.SelectedItem = rows[at + 1];
                e.Handled = true;
                break;
            case Key.Left:
                if (row.CanExpand && row.IsExpanded) row.ToggleExpandCommand.Execute(null);
                else if (row.Depth > 0)
                    list.SelectedItem = rows.Take(rows.IndexOf(row)).LastOrDefault(r => r.Depth < row.Depth);
                e.Handled = true;
                break;
            case Key.Space:
                row.IsChecked = row.IsChecked != true;
                e.Handled = true;
                break;
        }
    }
}
