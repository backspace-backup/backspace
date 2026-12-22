using System;
using System.IO;
using System.Linq;
using Backspace.Models;
using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// Which backups can use Windows file snapshots (VSS), and that a run without
/// administrator access goes on without them, never with a Windows prompt (U026).
/// </summary>
public class VssElevationTests
{
    // ---- VssElevationPolicy ----

    [Fact]
    public void Runs_without_access_use_a_copy_without_VSS_and_leave_the_setting()
    {
        // Runs never raise a Windows prompt (U026): without administrator
        // access they back up without VSS. The saved backup keeps VSS on.
        var backup = new Backup { Name = "Documents", UseVss = true, SourcePaths = { @"C:\Docs" } };
        var copy = VssElevationPolicy.WithoutVss(backup);
        Assert.False(copy.UseVss);
        Assert.True(backup.UseVss);
        Assert.Equal(backup.Id, copy.Id);
        Assert.Equal(backup.SourcePaths, copy.SourcePaths);
        Assert.NotSame(backup.SourcePaths, copy.SourcePaths);
        Assert.Contains("Allow administrator access", VssElevationPolicy.SkippedWithoutAccessWarning);
        Assert.Contains("Try again", VssElevationPolicy.SkippedPendingApprovalWarning);
        // The test host is not an activated service copy.
        Assert.Equal(OperatingSystem.IsWindows() ? VssElevationPolicy.SkippedWithoutAccessWarning : VssElevationPolicy.SkippedWithoutAccessWarningUnix, VssElevationPolicy.SkippedWarning());
        Assert.Contains("Allow administrator access", VssElevationPolicy.SkippedWithoutAccessWarningUnix);
        Assert.DoesNotContain("VSS", VssElevationPolicy.SkippedWithoutAccessWarning);
    }

    [Fact]
    public void Policy_VssOff_NoElevation()
    {
        var b = new Backup { UseVss = false };
        var d = VssElevationPolicy.Evaluate(b, isWindows: true, isAlreadyElevated: false);
        Assert.False(d.RequiresElevation);
        Assert.Contains("not configured for VSS", d.Reason);
    }

    [Fact]
    public void Policy_VssOn_NonWindows_NoElevation()
    {
        // VSS is Windows-only. The flag is harmless to leave true on a
        // backup that occasionally runs on macOS/Linux (rare but
        // happens for portable installs); the policy must just ignore
        // it on non-Windows.
        var b = new Backup { UseVss = true };
        var d = VssElevationPolicy.Evaluate(b, isWindows: false, isAlreadyElevated: false);
        Assert.False(d.RequiresElevation);
        Assert.Contains("Windows-only", d.Reason);
    }

    [Fact]
    public void Policy_VssOn_WindowsAlreadyElevated_NoElevation()
    {
        // The user launched Backspace as Administrator already (rare
        // for the GUI; common for the unattended CLI under a service
        // account). No second UAC needed — restic --use-fs-snapshot
        // works in-process.
        var b = new Backup { UseVss = true };
        var d = VssElevationPolicy.Evaluate(b, isWindows: true, isAlreadyElevated: true);
        Assert.False(d.RequiresElevation);
        Assert.Contains("already elevated", d.Reason);
    }

    [Fact]
    public void Policy_VssOn_WindowsNotElevated_RequiresElevation()
    {
        var b = new Backup { UseVss = true };
        var d = VssElevationPolicy.Evaluate(b, isWindows: true, isAlreadyElevated: false);
        Assert.True(d.RequiresElevation);
        Assert.Contains("not elevated", d.Reason);
    }
}
