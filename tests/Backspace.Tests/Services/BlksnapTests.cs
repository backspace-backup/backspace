using System;
using System.Buffers.Binary;
using System.Linq;
using Backspace.Services.Platform.Unix;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U338: what Backspace hands Veeam's blksnap module, checked on
/// every system against the module's own header (VAL-13.2): ioctl numbers,
/// structure layouts, the disk ranges of the storage file, and the installer's
/// root step. The module itself is exercised on GitHub's Ubuntu
/// (UnixFileSnapshotsTests, ext4 with blksnap).</summary>
public sealed class BlksnapTests
{
    [Fact]
    public void Ioctl_numbers_match_the_kernel_headers()
    {
        // FS_IOC_FIEMAP, as linux/fs.h defines it.
        Assert.Equal(0xC020660Bu, Blksnap.Fiemap);
        // _IOWR('F', 140, 56 bytes) and the blksnap numbers, by hand.
        Assert.Equal((3u << 30) | (56u << 16) | ((uint)'F' << 8) | 140u, Blksnap.FilterAttach);
        Assert.Equal((3u << 30) | (40u << 16) | ((uint)'F' << 8) | 141u, Blksnap.FilterDetach);
        Assert.Equal((3u << 30) | (56u << 16) | ((uint)'F' << 8) | 142u, Blksnap.FilterCtl);
        Assert.Equal((3u << 30) | (32u << 16) | ((uint)'V' << 8) | 1u, Blksnap.Create);
        Assert.Equal((1u << 30) | (16u << 16) | ((uint)'V' << 8) | 2u, Blksnap.Destroy);
        Assert.Equal((1u << 30) | (16u << 16) | ((uint)'V' << 8) | 3u, Blksnap.Take);
        Assert.Equal((2u << 30) | (16u << 16) | ((uint)'V' << 8) | 4u, Blksnap.Collect);
        Assert.Equal((2u << 30) | (4096u << 16) | ((uint)'V' << 8) | 5u, Blksnap.WaitEvent);
        // BLKSNAP_IOCTL_MOD is 32: SETLOG 33, APPEND_STORAGE 34, CHUNK_SIZE 35.
        Assert.Equal((1u << 30) | (40u << 16) | ((uint)'V' << 8) | 34u, Blksnap.AppendStorage);
        Assert.Equal((3u << 30) | (20u << 16) | ((uint)'V' << 8) | 35u, Blksnap.ChunkSize);
    }

    [Fact]
    public void Structures_are_laid_out_as_the_module_reads_them()
    {
        var attach = Blksnap.AttachArgs(0x1122334455667788);
        Assert.Equal(56, attach.Length);
        Assert.Equal(0x1122334455667788, BinaryPrimitives.ReadInt64LittleEndian(attach));
        Assert.Equal("blksnap", System.Text.Encoding.ASCII.GetString(attach, 8, 32).TrimEnd('\0'));
        Assert.All(attach[40..], b => Assert.Equal(0, b));

        var ctl = Blksnap.CtlArgs(7, 3, 16, 0x99);
        Assert.Equal(56, ctl.Length);
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(ctl.AsSpan(40)));
        Assert.Equal(16u, BinaryPrimitives.ReadUInt32LittleEndian(ctl.AsSpan(44)));
        Assert.Equal(0x99, BinaryPrimitives.ReadInt64LittleEndian(ctl.AsSpan(48)));

        var id = Guid.NewGuid();
        var append = Blksnap.AppendArgs(id, 5, 3, 0x77);
        Assert.Equal(40, append.Length);
        Assert.Equal(id, Blksnap.IdOf(append));
        Assert.Equal(5, BinaryPrimitives.ReadInt64LittleEndian(append.AsSpan(16)));
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(append.AsSpan(24)));
        Assert.Equal(0x77, BinaryPrimitives.ReadInt64LittleEndian(append.AsSpan(32)));

        Assert.Equal(40, Blksnap.NameArgs(1).Length);
        // The module's 16 id bytes come back unchanged.
        var raw = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        Assert.Equal(raw, Blksnap.IdBytes(Blksnap.IdOf(raw)));
    }

    [Fact]
    public void Storage_extents_become_whole_chunks_and_unusable_ones_are_left_out()
    {
        const uint chunk = 64 * 1024; // 128 sectors
        var ranges = Blksnap.Ranges(new (ulong, ulong, uint)[]
        {
            (1_048_576, 1_048_576, 0x800),         // unwritten (fallocated): 2048 sectors, 16 chunks
            (4_194_304, 100_000, 0),               // 195 sectors: one chunk
            (8_388_608, 60_000, 0),                // under one chunk: dropped
            (16_777_216, 1_048_576, 0x2000),       // shared with another file: never
            (33_554_432, 1_048_576, 0x4 | 0x1),    // delayed allocation: no disk block yet
            (33_554_433, 1_048_576, 0),            // not on a sector boundary
            (67_108_864, 2_097_152, 0x1),          // last extent
        }, chunk);
        Assert.Equal(new[]
        {
            new Blksnap.Range(2048, 2048),
            new Blksnap.Range(8192, 128),
            new Blksnap.Range(131072, 4096),
        }, ranges);
    }

    [Fact]
    public void Storage_takes_at_most_half_the_free_space_and_needs_one_gigabyte_of_it()
    {
        Assert.Null(Blksnap.Limit((2L << 30) - 1));
        Assert.Equal(1L << 30, Blksnap.Limit(2L << 30));
        Assert.Equal(10L << 30, Blksnap.Limit(20L << 30));
        Assert.Equal(64L << 30, Blksnap.Limit(1L << 40));
        Assert.Equal(1L << 30, Blksnap.FirstPortion(1L << 30));
        Assert.Equal(2L << 30, Blksnap.FirstPortion(64L << 30));
    }

    [Fact]
    public void The_installer_checks_the_pinned_source_and_reports_secure_boot()
    {
        var script = BlksnapInstaller.RootScript("12345678");
        Assert.Contains(BlksnapInstaller.Url, script);
        Assert.Contains("echo '" + BlksnapInstaller.Sha256 + "  '\"$d/blksnap.tar.gz\" | sha256sum -c -", script);
        // The download is checked before it is unpacked.
        Assert.True(script.IndexOf("sha256sum -c", StringComparison.Ordinal) < script.IndexOf("tar -xzf", StringComparison.Ordinal));
        Assert.Contains("dkms install -m blksnap -v " + BlksnapInstaller.Version, script);
        Assert.Contains("mokutil --generate-hash='12345678'", script);
        Assert.Contains(BlksnapInstaller.MokMarker, script);
        // A missing command doesn't read as a refused password.
        Assert.StartsWith("(\n", script);
        Assert.EndsWith("exit $r", script);
        Assert.Matches("^[0-9a-f]{64}$", BlksnapInstaller.Sha256);
        Assert.Matches("^[0-9a-f]{40}$", BlksnapInstaller.Commit);
    }

    [Fact]
    public void Linux_steps_for_secure_boot_name_the_password()
    {
        var text = Backspace.ViewModels.BackgroundBackupViewModel.MokSteps("87654321");
        Assert.Contains("87654321", text);
        Assert.Contains("Enroll MOK", text);
    }
}
