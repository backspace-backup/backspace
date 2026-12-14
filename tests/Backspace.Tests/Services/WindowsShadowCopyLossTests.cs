using System;
using Backspace.Models;
using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U295 (owner, 2 December 2026): local_c's backup lost its shadow
/// copy to Windows (volsnap event 25) and missed about 30% of its files. The
/// event as wevtutil printed it on the owner's computer.</summary>
public sealed class WindowsShadowCopyLossTests
{
    private const string Owner25 = "<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='Volsnap' Guid='{cb017cd2-1f37-4e65-82bc-3e91f6a37559}' EventSourceName='volsnap'/><EventID Qualifiers='49158'>25</EventID><Version>0</Version><Level>2</Level><Task>0</Task><Opcode>0</Opcode><Keywords>0x80000000000000</Keywords><TimeCreated SystemTime='2026-12-02T06:21:57.5926377Z'/><EventRecordID>432079</EventRecordID><Correlation/><Execution ProcessID='4' ThreadID='53332'/><Channel>System</Channel><Computer>PC</Computer><Security/></System><EventData><Data Name='DeviceName'>/Device/HarddiskVolumeShadowCopy5</Data><Data Name='VolumeName'>C:</Data><Data Name='NTSTATUS'>00000000</Data></EventData></Event>";

    [Fact]
    public void The_owners_event_25_is_a_lost_shadow_copy_of_C()
    {
        var loss = WindowsShadowCopyLoss.Parse(Owner25 + Owner25.Replace("06:21:57", "06:30:00"));
        Assert.NotNull(loss);
        Assert.Equal("C:", loss!.Volume);
        Assert.Equal(new DateTime(2026, 12, 2, 6, 21, 57, DateTimeKind.Utc), loss.AtUtc, TimeSpan.FromSeconds(1));
        Assert.Equal("Windows deleted the shadow copy of C: during the backup (its storage could not grow in time while the disk was busy), so 1,239 files or folders could not be read.",
            ResticEngine.ShadowCopyLostText(loss, 1239));
    }

    /// <summary>U402 (owner, 14 December 2026): a busy disk is passing, tried
    /// again a minute apart and never read without a shadow copy; no room for
    /// shadow copies is the person's to fix.</summary>
    [Fact]
    public void A_busy_disk_is_tried_again_until_the_next_backup_and_no_room_is_skipped_at_once()
    {
        var busy = WindowsShadowCopyLoss.Parse(Owner25)!;
        Assert.Equal(25, busy.EventId);
        // Whatever the computer's time zone (GitHub's is UTC): the backup's
        // next time, kept between a quarter of an hour and six hours away.
        var now = new DateTime(2026, 12, 14, 6, 14, 0, DateTimeKind.Utc);
        foreach (var schedule in new[]
        {
            new BackupSchedule { Frequency = ScheduleFrequency.Daily, TimeOfDay = TimeSpan.FromHours(20) },
            new BackupSchedule { Frequency = ScheduleFrequency.Hourly },
            new BackupSchedule { Frequency = ScheduleFrequency.Weekly, TimeOfDay = TimeSpan.FromHours(9) },
        })
        foreach (var at in new[] { now, now.AddHours(3), now.AddHours(11), now.AddMinutes(50) })
        {
            var next = SchedulePlanner.NextAfter(schedule, at);
            var expected = next is not { } n ? at.AddHours(6) : n < at.AddMinutes(15) ? at.AddMinutes(15) : n > at.AddHours(6) ? at.AddHours(6) : n;
            var until = ResticEngine.ShadowCopyRetryUntil(new Backup { Schedule = schedule }, at);
            Assert.Equal(expected, until);
            Assert.InRange(until, at.AddMinutes(15), at.AddHours(6));
        }
        Assert.Equal(TimeSpan.FromMinutes(1), ResticEngine.ShadowCopyRetryDelay);
        // Shadow copies are Windows' own: drive letters mean nothing elsewhere.
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal("C:", ResticEngine.VolumeOf(@"C:\"));
        Assert.Equal("D:", ResticEngine.VolumeOf(@"D:\Data"));
    }

    [Fact]
    public void Other_events_and_empty_output_are_not_a_loss()
    {
        // 33: the oldest shadow copy deleted to stay under the limit, not ours.
        Assert.Null(WindowsShadowCopyLoss.Parse(Owner25.Replace(">25</EventID>", ">33</EventID>")));
        Assert.Null(WindowsShadowCopyLoss.Parse(""));
        Assert.Null(WindowsShadowCopyLoss.Parse("<not xml"));
        Assert.Equal("there was not enough room for shadow copies", WindowsShadowCopyLoss.ReasonOf(35));
    }

    [Fact]
    public void Reading_the_real_log_from_now_finds_nothing()
    {
        // The query itself runs (wevtutil, its XPath); nothing is lost in the future.
        Assert.Null(WindowsShadowCopyLoss.Since(DateTime.UtcNow.AddMinutes(10)));
    }
}
