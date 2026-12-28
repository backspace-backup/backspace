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

    /// <summary>U462: about 120 lines in a week said the window had not
    /// responded; most of those times it had answered at once and the
    /// detector itself woke late.</summary>
    [Fact]
    public void Only_a_question_left_unanswered_counts_as_silence()
    {
        var silence = new UiStallWatchdog.Silence();
        // Hidden: asked, answered at once, looked at again 9 s later.
        Assert.Equal(0, silence.After(asked: 100_000, lastBeat: 100_002, now: 109_000));
        // A real freeze is counted from the first question it left unanswered.
        Assert.Equal(1_000, silence.After(109_000, 100_002, 110_000));
        Assert.Equal(9_000, silence.After(117_000, 100_002, 118_000));
        // It answers, late: over, and the next one starts afresh.
        Assert.Equal(0, silence.After(118_000, 118_400, 119_000));
        Assert.Equal(1_000, silence.After(119_000, 118_400, 120_000));
    }

    [Fact]
    public void No_snapshot_library_ships_any_more()
    {
        Assert.DoesNotContain(typeof(UiStallWatchdog).Assembly.GetReferencedAssemblies(), a => a.Name == "Microsoft.Diagnostics.NETCore.Client");
    }
}
