using System;
using System.Diagnostics;
using System.IO;

namespace Backspace.Services.Platform.Unix;

/// <summary>
/// Alert sounds on macOS and Linux (U337; owner, 7 December 2026: "Address
/// ALL the gaps"). Windows plays its system sounds; here the system's own
/// alert sounds are played by the system's own player:
/// <list type="bullet">
/// <item>macOS: <c>afplay</c> with the sounds in /System/Library/Sounds
/// (Basso for a failure or warning, Glass for success, Tink otherwise).</item>
/// <item>Linux: the freedesktop sound theme (dialog-warning, complete,
/// message) through <c>canberra-gtk-play</c>, else the file through
/// <c>pw-play</c> (PipeWire) or <c>paplay</c> (PulseAudio).</item>
/// </list>
/// When none is there the alert window still shows, as before.
/// </summary>
internal static class UnixSounds
{
    internal static string MacSoundFolder = "/System/Library/Sounds";
    internal static string[] LinuxSoundFolders = ["/usr/share/sounds/freedesktop/stereo"];

    /// <summary>The program and arguments that play the sound for
    /// <paramref name="severity"/> here; null when nothing can.</summary>
    internal static (string Program, string[] Args)? CommandFor(NotificationSeverity severity, Func<string, bool>? onPath = null)
    {
        onPath ??= OnPath;
        if (OperatingSystem.IsMacOS())
        {
            var name = severity switch
            {
                NotificationSeverity.Failure or NotificationSeverity.Warning => "Basso",
                NotificationSeverity.Success => "Glass",
                _ => "Tink",
            };
            var file = Path.Combine(MacSoundFolder, name + ".aiff");
            return File.Exists(file) ? ("afplay", [file]) : null;
        }
        if (OperatingSystem.IsLinux()) return LinuxCommand(severity, onPath);
        return null;
    }

    internal static (string Program, string[] Args)? LinuxCommand(NotificationSeverity severity, Func<string, bool> onPath)
    {
        var id = severity switch
        {
            NotificationSeverity.Failure or NotificationSeverity.Warning => "dialog-warning",
            NotificationSeverity.Success => "complete",
            _ => "message",
        };
        if (onPath("canberra-gtk-play")) return ("canberra-gtk-play", ["-i", id]);
        string? file = null;
        foreach (var folder in LinuxSoundFolders)
            foreach (var ext in new[] { ".oga", ".ogg", ".wav" })
                if (file is null && File.Exists(Path.Combine(folder, id + ext))) file = Path.Combine(folder, id + ext);
        if (file is null) return null;
        if (onPath("pw-play")) return ("pw-play", [file]);
        if (onPath("paplay")) return ("paplay", [file]);
        return null;
    }

    internal static bool OnPath(string program)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries))
            if (File.Exists(Path.Combine(dir, program))) return true;
        return false;
    }

    /// <summary>Plays it without waiting; a missing or failing player is
    /// silent.</summary>
    internal static void PlayFor(NotificationSeverity severity)
    {
        if (CommandFor(severity) is not { } command) return;
        try
        {
            var start = new ProcessStartInfo(command.Program) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in command.Args) start.ArgumentList.Add(a);
            var p = Process.Start(start);
            if (p is null) return;
            p.EnableRaisingEvents = true;
            p.Exited += (_, _) => p.Dispose();
            _ = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }
}
