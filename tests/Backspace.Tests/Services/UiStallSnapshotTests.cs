using System;
using System.IO;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U295/U296 (2 December 2026): no freeze ever left a snapshot, as
/// .NET 10's createdump refuses another process; and the laptop sleeping was
/// reported as a freeze of hours, using up the run's one snapshot.</summary>
public sealed class UiStallSnapshotTests
{
    [Fact]
    public void A_freeze_leaves_a_thread_snapshot()
    {
        using var workspace = new TempWorkspace();
        var folder = Path.Combine(workspace.Root, "logs");
        var path = UiStallWatchdog.TrySnapshot(folder);
        Assert.NotNull(path);
        Assert.True(new FileInfo(path!).Length > 10_000, "a triage dump of this process");
        // The next one replaces it.
        var second = UiStallWatchdog.TrySnapshot(folder);
        Assert.Single(Directory.GetFiles(folder, "window-stall-*.dmp"));
        Assert.Equal(second, Directory.GetFiles(folder, "window-stall-*.dmp")[0]);
    }

    [Fact]
    public void Sleep_is_not_a_freeze()
    {
        Assert.False(UiStallWatchdog.SleptThrough(1_050));
        Assert.True(UiStallWatchdog.SleptThrough(49_114_000));
    }
}
