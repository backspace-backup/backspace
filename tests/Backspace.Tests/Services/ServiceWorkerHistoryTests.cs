using System;
using System.IO;
using System.Linq;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U463: the Windows service's worker keeps its history in the
/// service's own folder. An erase and the checks run from Verify are recorded
/// by the window, in the other one, which the worker reads and never writes.</summary>
public sealed class ServiceWorkerHistoryTests : IDisposable
{
    private readonly string? _before = LogStore.WindowHistory;
    public void Dispose() => LogStore.WindowHistory = _before;

    [Fact]
    public void The_worker_sees_what_the_window_ran_and_leaves_its_history_alone()
    {
        using var folder = new TempWorkspace();
        var window = Path.Combine(folder.Sub("window"), "engine");
        var backup = new Backup { Name = "Documents" };
        RunRecord Run(RunKind kind, int hoursAgo) => new() { BackupId = backup.Id, BackupName = backup.Name, Kind = kind, Status = BackupRunStatus.Success,
            StartedUtc = DateTime.UtcNow.AddHours(-hoursAgo), EndedUtc = DateTime.UtcNow.AddHours(-hoursAgo).AddMinutes(1) };
        var erase = Run(RunKind.Erase, 1);
        new LogStore(window).AppendRun(erase);
        var saved = Directory.GetFiles(window, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllBytes);

        var worker = new LogStore();
        var own = Run(RunKind.Backup, 5);
        worker.AppendRun(own);
        Assert.DoesNotContain(worker.LoadHistoryByBackupId(backup.Id), r => r.Id == erase.Id);
        LogStore.WindowHistory = window;
        Assert.Equal([erase.Id, own.Id], new LogStore().LoadHistoryByBackupId(backup.Id).Select(r => r.Id));
        Assert.Equal([erase.Id, own.Id], new LogStore().LoadTimelineByBackupId(backup.Id).Select(r => r.Id));
        worker.AppendRun(Run(RunKind.Check, 0));
        // The window's store reads its own folder only.
        Assert.Equal([erase.Id], new LogStore(window).LoadHistoryByBackupId(backup.Id).Select(r => r.Id));
        Assert.Equal(saved.Keys.Order(), Directory.GetFiles(window, "*", SearchOption.AllDirectories).Order());
        Assert.All(saved, f => Assert.Equal(f.Value, File.ReadAllBytes(f.Key)));
        // Unreadable: the service's own runs still count.
        LogStore.WindowHistory = Path.Combine(folder.Sub("gone"), "engine");
        Assert.Contains(new LogStore().LoadHistoryByBackupId(backup.Id), r => r.Id == own.Id);
    }
}
