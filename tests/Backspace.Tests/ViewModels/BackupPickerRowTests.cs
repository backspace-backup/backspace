using System;
using Backspace.Models;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.ViewModels;

/// <summary>U285 (owner, 29 November 2026): "In Activity &amp; Logs, it still
/// says local_c Not backed up yet. Big issue." With the background service
/// running the backups, the window's saved settings hold no run results
/// (local_c read NeverRun there); the picker follows the card, which reads
/// the run history.</summary>
public sealed class BackupPickerRowTests
{
    [Fact]
    public void The_backup_picker_says_what_the_card_shows_not_the_window_settings()
    {
        var now = new DateTime(2026, 11, 29, 9, 0, 0, DateTimeKind.Local);
        var backup = new Backup { Name = "local_c" }; // LastRunStatus NeverRun, as in the owner's window settings
        BackupCardViewModel.Shown[backup.Id] = (BackupRunStatus.Success, now.AddHours(-1.5).ToUniversalTime());
        try
        {
            var row = BackupPickerRow.From("local_c", [backup], now);
            Assert.Equal("Last backup today 07:30 · completed", row.Last);
            Assert.True(row.IsOk);
            Assert.False(row.IsOff);
            // The negative case: a backup its card shows as never run.
            BackupCardViewModel.Shown[backup.Id] = null;
            Assert.Equal("Not backed up yet", BackupPickerRow.From("local_c", [backup], now).Last);
        }
        finally { BackupCardViewModel.Shown.TryRemove(backup.Id, out _); }
        // No card yet: the saved settings, as before.
        backup.LastRunStatus = BackupRunStatus.Failed; backup.LastRunEndUtc = now.AddDays(-1).ToUniversalTime();
        Assert.Equal("Last backup yesterday 09:00 · failed", BackupPickerRow.From("local_c", [backup], now).Last);
    }
}
