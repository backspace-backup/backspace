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
        var file = store.GetHistoryFile("backup-id");
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var holding = Hold(file, held, release);
        var refreshed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        store.HistoryRefreshed += id => refreshed.TrySetResult(id);
        Task<int>? elsewhere = null;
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
            Assert.True(held.IsSet, "The history was never held: this test shows nothing.");
        }
        finally { release.Set(); }

        Assert.Equal("backup-id", await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(2, store.LoadHistoryByBackupId("backup-id").Count);
        Assert.Equal(2, await elsewhere!.WaitAsync(TimeSpan.FromSeconds(30)));
    }

    /// <summary>U420 (owner, 18 December 2026): picking local_c in Activity &amp;
    /// logs held the window for 616 s. With no copy yet, the page that can say
    /// it is loading gets nothing at once instead of waiting, and is told when
    /// the history is in. The plain read still waits for its first copy.</summary>
    [AvaloniaFact]
    public async Task A_page_that_can_say_it_is_loading_never_waits_for_the_first_read()
    {
        using var workspace = new TempWorkspace();
        new LogStore().AppendRun(Run(0));
        var store = new LogStore();
        var file = store.GetHistoryFile("backup-id");
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var holding = Hold(file, held, release);
        var refreshed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        store.HistoryRefreshed += id => refreshed.TrySetResult(id);
        try
        {
            var clock = Stopwatch.StartNew();
            var shown = store.HistoryByBackupIdIfReady("backup-id");
            clock.Stop();
            Assert.Null(shown); // nothing yet: the page says it is loading
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"The window waited {clock.Elapsed.TotalMilliseconds:F0} ms for a held history.");
            await Task.Delay(500);
            Assert.False(refreshed.Task.IsCompleted);
            Assert.True(held.IsSet, "The history was never held: this test shows nothing.");
        }
        finally { release.Set(); }

        Assert.Equal("backup-id", await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Single(store.HistoryByBackupIdIfReady("backup-id")!);
    }

    /// <summary>Holds every opening of <paramref name="file"/> until released,
    /// as Windows does while it makes a shadow copy.</summary>
    private static IDisposable Hold(string file, ManualResetEventSlim held, ManualResetEventSlim release)
    {
        var before = RunHistoryFile.Opening;
        RunHistoryFile.Opening = opened =>
        {
            before?.Invoke(opened);
            if (opened != file || release.IsSet) return;
            held.Set(); release.Wait(TimeSpan.FromMinutes(1));
        };
        return new Undo(() => { release.Set(); RunHistoryFile.Opening = before; });
    }

    private sealed class Undo(Action undo) : IDisposable { public void Dispose() => undo(); }

    /// <summary>U433 (owner, 20 December 2026: "scary, says Last backup NEVER
    /// RUN for all of them"): a reader does not queue behind a writer's lock.
    /// A run being saved by the service held every card's first read.</summary>
    [AvaloniaFact]
    public async Task A_history_locked_by_its_writer_is_read_without_waiting()
    {
        using var workspace = new TempWorkspace();
        new LogStore().AppendRun(Run(0));
        var file = new LogStore().GetHistoryFile("backup-id");
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var writer = Task.Factory.StartNew(() =>
        {
            using (StateFileLock.Acquire(file)) { held.Set(); release.Wait(TimeSpan.FromMinutes(1)); }
        }, TaskCreationOptions.LongRunning);
        Assert.True(held.Wait(TimeSpan.FromSeconds(10)));
        try
        {
            var read = Task.Run(() => (new LogStore().LoadHistoryByBackupId("backup-id").Count, new LogStore().LoadTimelineByBackupId("backup-id").Count));
            Assert.Equal((1, 1), await read.WaitAsync(TimeSpan.FromSeconds(10)));
            // Nothing to read and a writer at work: it may be about to be
            // published, so this one does wait for the writer.
            System.IO.File.Delete(file);
            var none = Task.Run(() => RunHistoryFile.ReadShared(file, file, new System.Text.Json.JsonSerializerOptions()));
            await Task.Delay(500);
            Assert.False(none.IsCompleted, "No list while its writer works was taken for an empty history.");
            release.Set();
            Assert.Empty(await none.WaitAsync(TimeSpan.FromSeconds(30)));
        }
        finally { release.Set(); await writer; }
    }

    /// <summary>Reading while a writer replaces the list over and over never
    /// gives an empty or shorter one.</summary>
    [AvaloniaFact]
    public async Task Reading_while_the_list_is_replaced_never_finds_it_empty()
    {
        using var workspace = new TempWorkspace();
        for (var i = 0; i < 5; i++) new LogStore().AppendRun(Run(i));
        using var stop = new CancellationTokenSource();
        var writer = Task.Run(() => { var again = Run(9); while (!stop.IsCancellationRequested) new LogStore().AppendRun(again); });
        try
        {
            await Task.Run(() =>
            {
                var clock = Stopwatch.StartNew();
                var reads = 0;
                while (clock.Elapsed < TimeSpan.FromSeconds(4))
                {
                    Assert.InRange(new LogStore().LoadHistoryByBackupId("backup-id").Count, 5, 6);
                    reads++;
                }
                Assert.True(reads > 20, $"Only {reads} reads.");
            });
        }
        finally { stop.Cancel(); await writer; }
    }

    /// <summary>A history that is there but can't be read is an error, never
    /// a backup that has not run; the timeline beside it makes up for it.</summary>
    [AvaloniaFact]
    public void A_damaged_history_is_unreadable_not_empty()
    {
        using var workspace = new TempWorkspace();
        new LogStore().AppendRun(Run(0));
        var file = new LogStore().GetHistoryFile("backup-id");
        System.IO.File.WriteAllText(file, "[{ damaged");
        Assert.Single(new LogStore().LoadHistoryByBackupId("backup-id"));
        Assert.Single(new LogStore().LoadTimelineByBackupId("backup-id"));
        System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(file)!, "timeline.json"), "");
        Assert.Throws<HistoryUnreadableException>(() => new LogStore().LoadHistoryByBackupId("backup-id"));
        Assert.Throws<HistoryUnreadableException>(() => new LogStore().LoadTimelineByBackupId("backup-id"));
        // Another backup's history is its own matter, unless its runs are in there.
        Assert.Empty(new LogStore().LoadHistoryByBackupId("another-id"));
        System.IO.File.WriteAllText(file, "[{ \"backupId\": \"another-id\", damaged");
        Assert.Throws<HistoryUnreadableException>(() => new LogStore().LoadHistoryByBackupId("another-id"));
    }

    [AvaloniaFact]
    public void A_history_written_in_this_program_is_read_again_by_the_window()
    {
        using var workspace = new TempWorkspace();
        var store = new LogStore();
        store.AppendRun(Run(0));
        Assert.Single(store.LoadHistory("backup-id"));
        Assert.Single(store.LoadHistory("backup-id"));
        // Written on the window's thread, as Run now's result is: the copy is
        // stale at once, so the next read goes to the file (given the time to,
        // on a busy test machine) instead of showing the copy.
        var wait = LogStore.WindowWait;
        LogStore.WindowWait = TimeSpan.FromSeconds(20);
        try
        {
            new LogStore().AppendRun(Run(1));
            Assert.Equal(2, store.LoadHistory("backup-id").Count);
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
