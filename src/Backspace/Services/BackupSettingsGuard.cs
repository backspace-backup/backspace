using System;
using System.Threading;
using System.Threading.Tasks;

namespace Backspace.Services;

/// <summary>Keeps a backup's settings and its runs apart (U362, owner 10
/// December 2026: "What if a user edits a backup and then suddenly in the
/// background it starts running? ... absolutely careful to prevent bad
/// manipulation or conflicting settings").
///
/// Two kinds of cross-process gates per backup, shared by the window, the
/// background service and the command line:
/// <list type="bullet">
/// <item>The edit gate: held by Edit backup settings for as long as it can
/// change the settings.</item>
/// <item>Use slots: one held by each backup, check or cleanup of the backup
/// from just before it reads the settings until it has ended, including the
/// checks after a backup.</item>
/// </list>
/// A run passes through the edit gate to take its use slot (a turnstile),
/// and the editor takes the edit gate and then looks at the use slots. So a
/// run never starts while the settings can change, and the settings never
/// become changeable while a run is under way, whichever comes first: a run
/// that becomes due waits until the editor is saved or closed, then reads
/// the settings as saved; an editor opened during a run shows the settings
/// read-only until the run has really ended.</summary>
internal static class BackupSettingsGuard
{
    /// <summary>Runs of one backup at the same time, across processes. A
    /// backup and its checks after it take two; more than a few never run
    /// together, so a run waits only if every slot is taken.</summary>
    internal const int UseSlots = 16;

    /// <summary>Noted beside the edit gate while an editor holds it.</summary>
    internal const string EditorHolder = "Edit backup settings";

    private static string Hash(string backupId)
    {
        var h = System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(backupId ?? ""));
        return Convert.ToHexString(h, 0, 8).ToLowerInvariant();
    }

    internal static string EditName(string backupId) => $@"Local\Backspace-Edit-{Hash(backupId)}";
    internal static string UseName(string backupId, int slot) => $@"Local\Backspace-Use-{Hash(backupId)}-{slot}";
    internal static string WaitName(string backupId) => $@"Local\Backspace-EditWait-{Hash(backupId)}";

    /// <summary>Taken by a backup, check or cleanup before it reads the
    /// backup's settings; held until it has ended. Waits while the settings
    /// are open for editing.</summary>
    /// <param name="waiting">Told once, when the run starts waiting.</param>
    internal static async Task<IDisposable> UseAsync(string backupId, Action? waiting, CancellationToken ct)
    {
        CrossProcessGate? waitMark = null;
        var told = false;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var edit = new CrossProcessGate(EditName(backupId));
                if (edit.TryAcquire())
                {
                    try
                    {
                        for (var i = 0; i < UseSlots; i++)
                        {
                            var slot = new CrossProcessGate(UseName(backupId, i));
                            if (slot.TryAcquire()) return slot;
                            slot.Dispose();
                        }
                    }
                    finally { edit.Dispose(); }
                }
                else
                {
                    edit.Dispose();
                    // Says to the editor that a run waits for it.
                    if (waitMark is null)
                    {
                        var mark = new CrossProcessGate(WaitName(backupId));
                        if (mark.TryAcquire()) waitMark = mark; else mark.Dispose();
                    }
                    if (!told) { told = true; waiting?.Invoke(); }
                }
                await Task.Delay(TimeSpan.FromMilliseconds(400), ct).ConfigureAwait(false);
            }
        }
        finally { waitMark?.Dispose(); }
    }

    /// <summary>Whether a backup, check or cleanup of this backup is under
    /// way in any process.</summary>
    internal static bool InUse(string backupId)
    {
        for (var i = 0; i < UseSlots; i++)
        {
            using var probe = new CrossProcessGate(UseName(backupId, i));
            if (!probe.TryAcquire()) return true;
        }
        return false;
    }

    /// <summary>Whether a run of this backup waits for its editor.</summary>
    internal static bool RunWaiting(string backupId)
    {
        using var probe = new CrossProcessGate(WaitName(backupId));
        return !probe.TryAcquire();
    }

    /// <summary>Whether Edit backup settings has this backup open, in any
    /// process: the schedule leaves it due meanwhile and runs other backups.
    /// A run passing through the gate leaves no note, so it isn't mistaken
    /// for an editor; when unsure, false (the run itself then waits).</summary>
    internal static bool EditorOpen(string backupId)
    {
        try
        {
            using var probe = new CrossProcessGate(EditName(backupId));
            if (probe.TryAcquire()) return false;
            return CrossProcessGate.Holders.Read(EditName(backupId)) == EditorHolder;
        }
        catch (Exception) { return false; }
    }

    /// <summary>An editor in this process let go of a backup's settings.</summary>
    internal static event Action? EditorClosed;

    internal static void RaiseEditorClosed()
    {
        try { EditorClosed?.Invoke(); }
        catch (Exception) { /* a schedule wake-up is best effort: it wakes within a minute anyway */ }
    }
}

/// <summary>Why Edit backup settings shows the settings read-only.</summary>
internal enum EditBlock { None, Running, OpenElsewhere }

/// <summary>One Edit backup settings window's hold on a backup's settings
/// (U362). Holds the edit gate while the settings can change; released when
/// the editor and its save are done.</summary>
internal sealed class BackupEditSession(string backupId) : IDisposable
{
    private CrossProcessGate? _edit;
    private bool _disposed;

    internal string BackupId => backupId;

    /// <summary>True while this editor may change the settings.</summary>
    internal bool Holds => _edit is not null;

    /// <summary>Takes the settings for editing when nothing runs; says what
    /// stands in the way otherwise.</summary>
    internal EditBlock TryTake(int attempts = 5)
    {
        if (_disposed) return EditBlock.OpenElsewhere;
        if (_edit is not null) return EditBlock.None;
        // A run takes the edit gate for a moment on its way to its use slot:
        // a few short tries tell that from another editor holding it.
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            var edit = new CrossProcessGate(BackupSettingsGuard.EditName(backupId), BackupSettingsGuard.EditorHolder);
            bool taken;
            try { taken = edit.TryAcquire(); }
            catch { edit.Dispose(); throw; }
            if (taken)
            {
                if (BackupSettingsGuard.InUse(backupId)) { edit.Dispose(); return EditBlock.Running; }
                _edit = edit;
                return EditBlock.None;
            }
            edit.Dispose();
            if (attempt + 1 < attempts) Thread.Sleep(40);
        }
        return BackupSettingsGuard.InUse(backupId) ? EditBlock.Running : EditBlock.OpenElsewhere;
    }

    /// <summary>A run of this backup waits for this editor to be saved or closed.</summary>
    internal bool RunWaiting => Holds && BackupSettingsGuard.RunWaiting(backupId);

    public void Dispose()
    {
        _disposed = true;
        if (_edit is null) return;
        _edit.Dispose();
        _edit = null;
        BackupSettingsGuard.RaiseEditorClosed();
    }
}
