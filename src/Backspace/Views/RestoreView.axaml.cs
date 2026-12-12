using Avalonia.Controls;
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
    }
}
