using System;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U362 (owner, 10 December 2026): "What if a user edits a backup
/// and then suddenly in the background it starts running?" A run never
/// starts while the settings can change, and the settings never become
/// changeable while a run is under way, whichever comes first.</summary>
public sealed class BackupSettingsGuardTests
{
    private static string NewId() => "guard-" + Guid.NewGuid().ToString("N");

    [Fact]
    public async Task A_run_waits_while_the_settings_are_open_and_starts_once_they_close()
    {
        var id = NewId();
        using var editor = new BackupEditSession(id);
        Assert.Equal(EditBlock.None, editor.TryTake());
        Assert.True(editor.Holds);

        var toldWaiting = 0;
        var run = BackupSettingsGuard.UseAsync(id, () => Interlocked.Increment(ref toldWaiting), CancellationToken.None);
        await Task.Delay(1500);
        Assert.False(run.IsCompleted);
        Assert.Equal(1, toldWaiting);
        Assert.True(editor.RunWaiting);

        editor.Dispose();
        using var use = await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(BackupSettingsGuard.InUse(id));
        Assert.Equal(1, toldWaiting);
    }

    [Fact]
    public async Task The_settings_cannot_be_taken_while_a_run_is_under_way()
    {
        var id = NewId();
        var use = await BackupSettingsGuard.UseAsync(id, null, CancellationToken.None);
        using var editor = new BackupEditSession(id);
        Assert.Equal(EditBlock.Running, editor.TryTake());
        Assert.False(editor.Holds);
        // A run holding nothing back: the editor is not left holding the gate.
        using (var second = await BackupSettingsGuard.UseAsync(id, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)))
            Assert.True(BackupSettingsGuard.InUse(id));

        use.Dispose();
        Assert.False(BackupSettingsGuard.InUse(id));
        Assert.Equal(EditBlock.None, editor.TryTake());
        Assert.True(editor.Holds);
        Assert.False(editor.RunWaiting);
    }

    [Fact]
    public void A_second_editor_sees_the_settings_open_elsewhere_and_another_backup_is_unaffected()
    {
        var id = NewId();
        using var first = new BackupEditSession(id);
        Assert.Equal(EditBlock.None, first.TryTake());
        using var second = new BackupEditSession(id);
        Assert.Equal(EditBlock.OpenElsewhere, second.TryTake());
        Assert.False(second.Holds);

        using var other = new BackupEditSession(NewId());
        Assert.Equal(EditBlock.None, other.TryTake());

        first.Dispose();
        Assert.Equal(EditBlock.None, second.TryTake());
    }

    [Fact]
    public void The_schedule_sees_an_open_editor_and_is_woken_when_it_closes()
    {
        var id = NewId();
        Assert.False(BackupSettingsGuard.EditorOpen(id));
        var woken = 0;
        void Wake() => Interlocked.Increment(ref woken);
        BackupSettingsGuard.EditorClosed += Wake;
        try
        {
            var editor = new BackupEditSession(id);
            Assert.Equal(EditBlock.None, editor.TryTake());
            Assert.True(BackupSettingsGuard.EditorOpen(id));
            Assert.False(BackupSettingsGuard.EditorOpen(NewId()));
            editor.Dispose();
            Assert.False(BackupSettingsGuard.EditorOpen(id));
            Assert.True(woken >= 1);
            // A read-only editor never held the settings: the schedule never saw it as open.
            using (var use = BackupSettingsGuard.UseAsync(id, null, CancellationToken.None).GetAwaiter().GetResult())
            {
                var viewer = new BackupEditSession(id);
                Assert.Equal(EditBlock.Running, viewer.TryTake());
                Assert.False(BackupSettingsGuard.EditorOpen(id));
                viewer.Dispose();
            }
        }
        finally { BackupSettingsGuard.EditorClosed -= Wake; }
    }

    [Fact]
    public async Task A_waiting_run_can_be_cancelled_and_leaves_no_mark()
    {
        var id = NewId();
        using var editor = new BackupEditSession(id);
        Assert.Equal(EditBlock.None, editor.TryTake());
        using var stop = new CancellationTokenSource();
        var run = BackupSettingsGuard.UseAsync(id, null, stop.Token);
        await Task.Delay(600);
        Assert.True(editor.RunWaiting);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(editor.RunWaiting);
        Assert.False(BackupSettingsGuard.InUse(id));
    }
}
