using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// U383 (owner, 11 December 2026, on U296: "both done"): the window never
/// waits on a history file. While Windows makes a shadow copy it holds file
/// openings, and the window, rereading history every few seconds, froze for
/// seconds. Here another thread holds the history file the way that did:
/// the window's thread gets its last copy at once, and is told when the new
/// one is in; any other thread still waits and reads the file itself.
/// </summary>
public sealed class LogStoreWindowCopyTests
{
    [AvaloniaFact]
    public async Task The_window_gets_its_last_copy_while_the_history_is_held_and_is_told_when_the_new_one_is_in()
    {
        using var workspace = new TempWorkspace();
        var store = new LogStore();
        new LogStore().AppendRun(Run(0));
        Assert.True(Avalonia.Threading.Dispatcher.UIThread.CheckAccess());
        // Nothing to show yet: the first read waits for the file.
        Assert.Single(store.LoadHistoryByBackupId("backup-id"));

        // Another run is saved, then the history is held (as Windows holds
        // file openings while it makes a shadow copy).
        await Task.Run(() => new LogStore().AppendRun(Run(1)));
        var file = store.GetHistoryFile("shared");
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = Task.Factory.StartNew(() =>
        {
            using (StateFileLock.Acquire(file)) { held.Set(); release.Wait(TimeSpan.FromMinutes(1)); }
        }, TaskCreationOptions.LongRunning);
        Assert.True(held.Wait(TimeSpan.FromSeconds(10)));
        var refreshed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        store.HistoryRefreshed += id => refreshed.TrySetResult(id);
        Task<int>? elsewhere = null;
        // The program's own wait: the suite waits longer (TestSetup).
        var wait = LogStore.WindowWait;
        LogStore.WindowWait = TimeSpan.FromMilliseconds(250);
        try
        {
            var clock = Stopwatch.StartNew();
            var shown = store.LoadHistoryByBackupId("backup-id");
            clock.Stop();
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"The window waited {clock.Elapsed.TotalMilliseconds:F0} ms for a held history.");
            Assert.Single(shown);
            // Off the window's thread a read still waits for the file, as before.
            elsewhere = Task.Run(() => new LogStore().LoadHistoryByBackupId("backup-id").Count);
            await Task.Delay(1000);
            Assert.False(elsewhere.IsCompleted, "A read off the window's thread didn't wait for the held history.");
            Assert.False(refreshed.Task.IsCompleted);
        }
        finally { release.Set(); await holder; LogStore.WindowWait = wait; }

        Assert.Equal("backup-id", await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(2, store.LoadHistoryByBackupId("backup-id").Count);
        Assert.Equal(2, await elsewhere!.WaitAsync(TimeSpan.FromSeconds(30)));
    }

    [AvaloniaFact]
    public void A_history_written_in_this_program_is_read_again_by_the_window()
    {
        using var workspace = new TempWorkspace();
        var store = new LogStore();
        store.AppendRun(Run(0));
        Assert.Single(store.LoadHistory("shared"));
        Assert.Single(store.LoadHistory("shared"));
        // Written on the window's thread, as Run now's result is: the copy is
        // stale at once, so the next read goes to the file (given the time to,
        // on a busy test machine) instead of showing the copy.
        var wait = LogStore.WindowWait;
        LogStore.WindowWait = TimeSpan.FromSeconds(20);
        try
        {
            new LogStore().AppendRun(Run(1));
            Assert.Equal(2, store.LoadHistory("shared").Count);
        }
        finally { LogStore.WindowWait = wait; }
    }

    private static RunRecord Run(int sequence) => new()
    {
        BackupId = "backup-id", BackupName = "shared",
        StartedUtc = new DateTime(2026, 12, 11, 0, 0, 0, DateTimeKind.Utc).AddMinutes(sequence),
        EndedUtc = new DateTime(2026, 12, 11, 0, 0, 1, DateTimeKind.Utc).AddMinutes(sequence),
        Status = BackupRunStatus.Success,
    };
}
