using System;
using System.IO;
using System.Linq;
using Backspace.Services.WebDav;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U438: files opened in a mounted backup were copied, no longer
/// encrypted, to this computer's engine folder and stayed there for good.</summary>
public sealed class MountCacheTests
{
    [Fact]
    public void What_a_mount_copied_goes_when_it_ends_and_another_mounts_copies_stay()
    {
        using var ws = new TempWorkspace("mount-cache");
        using var other = MountCache.Open(ws.Root);
        File.WriteAllText(Path.Combine(other.Folder, "kept.txt"), "still mounted");
        var ended = MountCache.Open(ws.Root);
        Directory.CreateDirectory(Path.Combine(ended.Folder, "files", "ab"));
        File.WriteAllText(Path.Combine(ended.Folder, "files", "ab", "copy"), "a private letter");
        ended.Dispose();
        Assert.False(Directory.Exists(ended.Folder));
        Assert.True(File.Exists(Path.Combine(other.Folder, "kept.txt")));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(other.Folder));
    }

    [Fact]
    public void The_next_start_removes_what_ended_mounts_and_earlier_versions_left_only()
    {
        using var ws = new TempWorkspace("mount-cache");
        // 1.24 and before: a folder per backup, never removed.
        var old = Directory.CreateDirectory(Path.Combine(ws.Root, "3f2a", "v2-ABC", "files")).FullName;
        File.WriteAllText(Path.Combine(old, "letter.txt"), "opened once, months ago");
        // A Backspace that ended without unmounting: its file is no longer held.
        var crashed = Directory.CreateDirectory(Path.Combine(ws.Root, Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(crashed, MountCache.LockName), "");
        // Another Backspace has just made its folder, not its file yet.
        var starting = Directory.CreateDirectory(Path.Combine(ws.Root, Guid.NewGuid().ToString("N"))).FullName;
        using var mounted = MountCache.Open(ws.Root);

        MountCache.RemoveLeftovers(ws.Root);

        Assert.Equal(new[] { starting, mounted.Folder }.Order(), Directory.GetDirectories(ws.Root).Order());
        MountCache.RemoveLeftovers(Path.Combine(ws.Root, "never made"));
    }
}
