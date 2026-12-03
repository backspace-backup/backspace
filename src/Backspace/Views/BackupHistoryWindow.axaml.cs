using Avalonia.Controls;
using Avalonia.Interactivity;
using Backspace.Services;
using Backspace.ViewModels;

namespace Backspace.Views;

public partial class BackupHistoryWindow : Window
{
    public BackupHistoryWindow()
    {
        InitializeComponent();
        KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Escape) { e.Handled = true; Close(); } };
    }
    private void OnClose(object? sender, RoutedEventArgs e) => Close();
    private async void OnShowChanges(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: BackupHistoryRow row } || DataContext is not BackupHistoryViewModel vm) return;
        if (vm.RunFor(row.RunId) is not { Run: { } run } found) return;
        var changes = new RunChangesViewModel(found.Backup, run, vm.Runs);
        var window = new RunChangesWindow { DataContext = changes };
        window.Show(this);
        await changes.LoadAsync(ServiceLocator.Engine);
    }

    private void OnOpenLive(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: BackupHistoryRow row }) return;
        Close();
        AppNavigator.OpenLive(row.BackupId);
    }

    private void OnOpenLog(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: BackupHistoryRow row }) return;
        Close();
        AppNavigator.OpenRun(row.BackupId, row.RunId);
    }
}
