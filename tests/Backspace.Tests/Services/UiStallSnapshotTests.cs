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
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var path = UiStallWatchdog.TrySnapshot(folder);
        // U331: never longer than its limit (on macOS the runtime's dump helper
        // never finished, and held the whole test run for 15 minutes).
        Assert.True(watch.Elapsed < UiStallWatchdog.SnapshotLimit + TimeSpan.FromSeconds(10), $"The snapshot took {watch.Elapsed}.");
        // macOS: the runtime can't snapshot itself there (GitHub's machines); it
        // gives up in time, saying so in the log.
        if (OperatingSystem.IsMacOS() && path is null) return;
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
