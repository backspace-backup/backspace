using System;
using System.Collections.Generic;
using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U387 A: while a backup runs, on mains power only, the computer
/// doesn't sleep by itself; one hold for several backups; let go on battery
/// and when the last backup ends.</summary>
public class BackupKeepAwakeTests
{
    private sealed class FakeHold : IDisposable
    {
        public bool Released;
        public void Dispose() => Released = true;
    }

    [Fact]
    public void Held_on_mains_during_backups_only_and_let_go_on_battery()
    {
        var battery = false;
        var holds = new List<FakeHold>();
        // The test looks itself: the timer's first look is at once, then hourly.
        var keep = new BackupKeepAwake(() => battery,
            reason => { Assert.Equal(BackupKeepAwake.Reason, reason); var h = new FakeHold(); lock (holds) holds.Add(h); return h; },
            TimeSpan.FromHours(1));
        {
            Assert.False(keep.Holding);
            var first = keep.Start();
            keep.Refresh();
            Assert.True(keep.Holding);
            var second = keep.Start(); // two backups at once: one hold
            keep.Refresh();
            Assert.Single(holds);

            battery = true; // unplugged
            keep.Refresh();
            Assert.False(keep.Holding);
            Assert.True(holds[0].Released);
            battery = false; // plugged in again
            keep.Refresh();
            Assert.True(keep.Holding);
            Assert.Equal(2, holds.Count);

            first.Dispose();
            first.Dispose(); // ending twice counts once
            Assert.True(keep.Holding); // the other backup still runs
            second.Dispose();
            Assert.False(keep.Holding);
            Assert.True(holds[1].Released);
            keep.Refresh(); // a late look after the end takes nothing
            Assert.False(keep.Holding);
            Assert.Equal(2, holds.Count);
        }
    }

    [Fact]
    public void On_battery_from_the_start_nothing_is_held()
    {
        var taken = 0;
        var keep = new BackupKeepAwake(() => true, _ => { taken++; return new FakeHold(); }, TimeSpan.FromHours(1));
        {
            using (keep.Start()) { keep.Refresh(); Assert.False(keep.Holding); }
            Assert.Equal(0, taken);
        }
    }

    /// <summary>The system's own hold is taken and let go without error on
    /// each system: Windows' power request, macOS' caffeinate, Linux's
    /// systemd-inhibit (where a session allows it).</summary>
    [Fact]
    public void The_systems_own_hold_is_taken_and_let_go()
    {
        var held = BackupKeepAwake.HoldOnThisSystem(BackupKeepAwake.Reason);
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) Assert.NotNull(held);
        held?.Dispose();
        held?.Dispose();
    }
}
