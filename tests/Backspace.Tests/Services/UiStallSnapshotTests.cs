using System.IO;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>The window-freeze watch (U247, U295, U296). The thread snapshots
/// it saved until 11 December 2026 are gone with their library (U296); the
/// ones left in the logs folder are removed.</summary>
public sealed class UiStallSnapshotTests
{
    [Fact]
    public void Snapshots_left_by_earlier_versions_are_removed_and_nothing_else()
    {
        using var workspace = new TempWorkspace();
        var folder = Directory.CreateDirectory(Path.Combine(workspace.Root, "logs-app")).FullName;
        File.WriteAllBytes(Path.Combine(folder, "window-stall-20261208-074519.dmp"), new byte[16]);
        File.WriteAllBytes(Path.Combine(folder, "window-stall-20261207-200201.dmp"), new byte[16]);
        File.WriteAllText(Path.Combine(folder, "app-20261208.log"), "kept");
        File.WriteAllText(Path.Combine(folder, "other.dmp"), "kept");

        Assert.Equal(2, UiStallWatchdog.RemoveOldSnapshots(folder));

        Assert.Empty(Directory.GetFiles(folder, "window-stall-*"));
        Assert.True(File.Exists(Path.Combine(folder, "app-20261208.log")));
        Assert.True(File.Exists(Path.Combine(folder, "other.dmp")));
        Assert.Equal(0, UiStallWatchdog.RemoveOldSnapshots(Path.Combine(folder, "missing")));
    }

    [Fact]
    public void The_computer_sleeping_is_not_a_freeze()
    {
        Assert.False(UiStallWatchdog.SleptThrough(1_050));
        Assert.True(UiStallWatchdog.SleptThrough(49_114_000));
    }

    [Fact]
    public void No_snapshot_library_ships_any_more()
    {
        Assert.DoesNotContain(typeof(UiStallWatchdog).Assembly.GetReferencedAssemblies(), a => a.Name == "Microsoft.Diagnostics.NETCore.Client");
    }
}
