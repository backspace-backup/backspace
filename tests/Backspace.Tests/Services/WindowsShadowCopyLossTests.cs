using System;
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

    [Fact]
    public void A_retry_whose_shadow_copy_Windows_refused_says_both_and_a_busy_disk_gets_its_own_advice()
    {
        // U402, the owner's local_c on 13 December 2026: the shared shadow copy
        // went at 20:13:30, the retry's was deleted while made at 20:16:29.
        var first = WindowsShadowCopyLoss.Parse(Owner25)!;
        var second = WindowsShadowCopyLoss.Parse(Owner25.Replace("06:21:57", "06:24:57"))!;
        Assert.Equal(25, first.EventId);
        Assert.Equal("Windows deleted the shadow copy of C: during the backup (its storage could not grow in time while the disk was busy). Backed up again, but Windows couldn't make a new one (its storage could not grow in time while the disk was busy), so files were read straight from the disk. 29 files or folders couldn't be read, for example x (another program has it open). The rest of the backup is saved; the log lists each one.",
            ResticEngine.ShadowCopyRefusedAgainText(first, second, "29 files or folders couldn't be read, for example x (another program has it open). The rest of the backup is saved; the log lists each one."));
        // A busy disk: more room for shadow copies doesn't help (event 25).
        Assert.DoesNotContain("Max Usage", ResticEngine.ShadowCopyAdvice(first));
        var full = WindowsShadowCopyLoss.Parse(Owner25.Replace(">25</EventID>", ">36</EventID>"))!;
        Assert.Equal(36, full.EventId);
        Assert.Contains("Max Usage", ResticEngine.ShadowCopyAdvice(full));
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
