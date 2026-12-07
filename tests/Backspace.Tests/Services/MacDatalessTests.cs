using System;
using System.Diagnostics;
using System.IO;
using Backspace.Models;
using Backspace.Services;
using Backspace.Services.Platform.Unix;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U334 (owner, 7 December 2026: "Address ALL the gaps"): on macOS a
/// backup read files kept only in the cloud, which downloads them.</summary>
public sealed class MacDatalessTests
{
    /// <summary>On GitHub's Mac: the flags are read from the right place in
    /// struct stat. chflags hidden sets UF_HIDDEN (0x8000), which must show,
    /// and a local file is not dataless. Apple reserves SF_DATALESS to the
    /// kernel, so a dataless file can't be made here; the flag value is
    /// sys/stat.h's, the one restic checks.</summary>
    [Fact]
    public void Macos_reads_a_files_flags()
    {
        using var ws = new TempWorkspace("dataless");
        var file = Path.Combine(ws.Root, "local.txt");
        File.WriteAllText(file, "here");
        if (!OperatingSystem.IsMacOS()) { Assert.Null(MacDataless.Flags(file)); return; }
        Assert.Equal(0u, MacDataless.Flags(file));
        Assert.False(MacDataless.IsDataless(file));
        Assert.Equal(FileAttributes.Normal, MacDataless.Mark(file, FileAttributes.Normal));
        using (var p = Process.Start("chflags", ["hidden", file])) p.WaitForExit();
        Assert.Equal(0x8000u, MacDataless.Flags(file));
        Assert.Null(MacDataless.Flags(Path.Combine(ws.Root, "missing")));
        Assert.Equal(0x40000000u, MacDataless.DatalessFlag);
    }

    [Fact]
    public void A_dataless_file_counts_as_online_only_like_a_windows_placeholder()
        => Assert.True(CloudFileBehavior.IsCloudOnly(FileAttributes.Normal | CloudFileBehavior.RecallOnDataAccess));

    /// <summary>restic is told to skip them on Windows and macOS; Linux has no
    /// online-only files, so the flag would do nothing there.</summary>
    [Fact]
    public void Restic_is_told_to_skip_online_only_files_where_they_exist()
    {
        var flags = ResticEngine.BuildBackupFlags(new Backup { ExcludeCloudFiles = true });
        Assert.Equal(!OperatingSystem.IsLinux(), flags.Contains("--exclude-cloud-files"));
        Assert.DoesNotContain("--exclude-cloud-files", ResticEngine.BuildBackupFlags(new Backup { ExcludeCloudFiles = false }));
    }
}
