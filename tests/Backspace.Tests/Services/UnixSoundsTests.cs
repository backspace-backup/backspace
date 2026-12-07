using System;
using System.IO;
using Backspace.Services;
using Backspace.Services.Platform.Unix;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U337 (owner, 7 December 2026: "Address ALL the gaps"): alerts
/// were silent on macOS and Linux.</summary>
public sealed class UnixSoundsTests
{
    [Fact]
    public void Linux_plays_the_freedesktop_sound_with_the_player_it_has()
    {
        using var ws = new TempWorkspace("sounds");
        var saved = UnixSounds.LinuxSoundFolders;
        try
        {
            UnixSounds.LinuxSoundFolders = [ws.Root];
            // canberra plays by name, without needing the file.
            Assert.Equal(("canberra-gtk-play", new[] { "-i", "dialog-warning" }),
                Flat(UnixSounds.LinuxCommand(NotificationSeverity.Failure, p => p == "canberra-gtk-play")));
            // No canberra and no file: nothing to play.
            Assert.Null(UnixSounds.LinuxCommand(NotificationSeverity.Failure, p => p == "pw-play"));
            File.WriteAllText(Path.Combine(ws.Root, "complete.oga"), "");
            var pipewire = UnixSounds.LinuxCommand(NotificationSeverity.Success, p => p is "pw-play" or "paplay");
            Assert.Equal("pw-play", pipewire!.Value.Program);
            Assert.Equal(Path.Combine(ws.Root, "complete.oga"), pipewire.Value.Args[0]);
            Assert.Equal("paplay", UnixSounds.LinuxCommand(NotificationSeverity.Success, p => p == "paplay")!.Value.Program);
            Assert.Null(UnixSounds.LinuxCommand(NotificationSeverity.Success, _ => false));
        }
        finally { UnixSounds.LinuxSoundFolders = saved; }
    }

    private static (string, string[])? Flat((string Program, string[] Args)? c) => c is { } v ? (v.Program, v.Args) : null;

    /// <summary>On GitHub's macOS machine the system's own sounds are found
    /// (Basso for a failure); Windows keeps its own system sounds.</summary>
    [Fact]
    public void This_system_has_a_sound_for_a_failure()
    {
        var command = UnixSounds.CommandFor(NotificationSeverity.Failure);
        if (OperatingSystem.IsWindows()) { Assert.Null(command); return; }
        if (OperatingSystem.IsMacOS())
        {
            Assert.Equal("afplay", command!.Value.Program);
            Assert.EndsWith("Basso.aiff", command.Value.Args[0]);
            Assert.EndsWith("Glass.aiff", UnixSounds.CommandFor(NotificationSeverity.Success)!.Value.Args[0]);
        }
        // Linux servers (GitHub's) have no sound theme: nothing to assert
        // beyond not failing; the choice is covered above.
    }
}
