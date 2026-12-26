using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Backspace.Localization;
using Backspace.ViewModels;

namespace Backspace.Views;

/// <summary>More, on a backup's card and on its row in the list (U445).</summary>
internal static class BackupMenu
{
    /// <summary>A card's More: its settings, its place, its removal; the rest
    /// has buttons beside it.</summary>
    internal static MenuFlyout ForCard(BackupsViewModel backups, BackupCardViewModel card, bool ordered = true)
    {
        var menu = new MenuFlyout();
        // Always: read-only while the backup runs (U360, U361).
        menu.Items.Add(Edit(backups, card));
        AddOrderAndRemoval(menu, backups, card, ordered);
        return menu;
    }

    /// <summary>A row's More: everything its card offers, as the row has no
    /// room for it.</summary>
    /// <param name="withButtons">On a right click: what the row's buttons do too.</param>
    internal static MenuFlyout ForRow(BackupsViewModel backups, BackupRowViewModel row, bool withButtons = false)
    {
        var card = row.Card;
        var menu = new MenuFlyout();
        if (withButtons)
        {
            menu.Items.Add(card.ShowsStop ? Item(Tr.Get("BackupCard_Stop"), backups.CancelRunCommand, card)
                : Item(Tr.Get("BackupCard_RunNow"), backups.RunNowCommand, card, card, nameof(BackupCardViewModel.CanRunNow), nameof(BackupCardViewModel.RunNowTooltip)));
            menu.Items.Add(Item(Tr.Get("BackupCard_RestoreFiles"), backups.RestoreFilesCommand, card, card, nameof(BackupCardViewModel.CanUseSnapshots), nameof(BackupCardViewModel.RestoreFilesTooltip)));
        }
        if (card.CanRunAnyway) menu.Items.Add(Item(Tr.Get("BackupCard_RunNowAnyway"), backups.RunNowAnywayCommand, card));
        menu.Items.Add(Edit(backups, card));
        menu.Items.Add(Item(Tr.Get("BackupCard_Activity"), backups.ShowActivityHistoryCommand, card));
        if (card.CanMountSnapshot)
        {
            var mount = Item(card.MountActionLabel, card.MountInExplorerCommand, null, card, nameof(BackupCardViewModel.CanMountOrUnmount), nameof(BackupCardViewModel.MountTooltip));
            // The mount's progress, drive and errors show in the card.
            mount.Click += (_, _) => row.IsOpen = true;
            menu.Items.Add(mount);
        }
        menu.Items.Add(Item(card.TestRestoreActionLabel, backups.TestRestoreCommand, card, card, nameof(BackupCardViewModel.TestRestoreEnabled), nameof(BackupCardViewModel.TestRestoreTooltip)));
        AddOrderAndRemoval(menu, backups, card, ordered: row.List.InOwnOrder);
        return menu;
    }

    private static MenuItem Edit(BackupsViewModel backups, BackupCardViewModel card)
        => Item(Tr.Get("Code_BackupCard_EditBackupSettings"), backups.EditCommand, card, card, tooltip: nameof(BackupCardViewModel.EditTooltip));

    /// <param name="ordered">False while the list is sorted by a column or
    /// filtered: a move would not show there.</param>
    private static void AddOrderAndRemoval(MenuFlyout menu, BackupsViewModel backups, BackupCardViewModel card, bool ordered = true)
    {
        // The order of Backups, which backups waiting for the same
        // destination also follow (U304, U303). Allowed while one runs.
        var up = Item(Tr.Get("Code_BackupCard_MoveUp"), backups.MoveUpCommand, card);
        var down = Item(Tr.Get("Code_BackupCard_MoveDown"), backups.MoveDownCommand, card);
        up.IsEnabled = ordered && backups.CanMove(card, -1);
        down.IsEnabled = ordered && backups.CanMove(card, +1);
        if (!ordered)
            foreach (var move in new[] { up, down })
            {
                ToolTip.SetTip(move, Tr.Get("Code_BackupList_MoveWhenNotSorted"));
                ToolTip.SetShowOnDisabled(move, true);
            }
        menu.Items.Add(new Separator());
        menu.Items.Add(up);
        menu.Items.Add(down);
        menu.Items.Add(new Separator());
        menu.Items.Add(Item(Tr.Get("Code_BackupCard_RemoveBackup"), backups.DeleteCommand, card, card, nameof(BackupCardViewModel.CanEditWhileIdle), nameof(BackupCardViewModel.DeleteTooltip)));
    }

    private static MenuItem Item(string label, ICommand command, object? parameter, BackupCardViewModel? card = null, string? enabledWhen = null, string? tooltip = null)
    {
        var item = new MenuItem { Header = label, Command = command, CommandParameter = parameter };
        if (enabledWhen is not null) item.Bind(InputElement.IsEnabledProperty, new Binding(enabledWhen) { Source = card });
        if (tooltip is not null)
        {
            item.Bind(ToolTip.TipProperty, new Binding(tooltip) { Source = card });
            ToolTip.SetShowOnDisabled(item, true);
        }
        return item;
    }
}
