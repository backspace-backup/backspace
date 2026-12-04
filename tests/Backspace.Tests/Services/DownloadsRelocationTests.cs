using System;
using System.IO;
using Backspace.Services;
using Backspace.Tests.Scenarios;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// U301 (owner, 4 December 2026): "Can you confirm it'll work regardless of
/// language, and also do the equivalent on Mac/Linux?" The folders come from
/// the system, not from their names, and the move works the same with
/// Backspace.exe, the Linux program and Backspace.app. These run on Windows
/// here and on Linux and macOS in the cross-platform workflow.
/// A stand-in profile replaces the account's folders.
/// </summary>
[Collection(ScenarioCollection.Name)] // Shares the stand-in profile variable with S121.
public sealed class DownloadsRelocationTests
{
    [Fact]
    public void Linux_names_its_folders_in_the_persons_language()
    {
        const string french = """
            # This file is written by xdg-user-dirs-update
            XDG_DESKTOP_DIR="$HOME/Bureau"
            XDG_DOWNLOAD_DIR="$HOME/Téléchargements"
            XDG_DOCUMENTS_DIR="$HOME/Documents"
            XDG_MUSIC_DIR="$HOME/"
            XDG_VIDEOS_DIR="/media/data/Vidéos"
            """;
        Assert.Equal("/home/camille/Téléchargements", DownloadsRelocation.ParseUserDirs(french, "XDG_DOWNLOAD_DIR", "/home/camille"));
        Assert.Equal("/home/camille/Documents", DownloadsRelocation.ParseUserDirs(french, "XDG_DOCUMENTS_DIR", "/home/camille"));
        Assert.Equal("/media/data/Vidéos", DownloadsRelocation.ParseUserDirs(french, "XDG_VIDEOS_DIR", "/home/camille"));
        // Set to the home folder: the desktop turned it off.
        Assert.Equal("", DownloadsRelocation.ParseUserDirs(french, "XDG_MUSIC_DIR", "/home/camille"));
        // Not listed: the usual ~/Downloads is used instead.
        Assert.Null(DownloadsRelocation.ParseUserDirs(french, "XDG_PICTURES_DIR", "/home/camille"));
        // A commented-out line is not read.
        Assert.Null(DownloadsRelocation.ParseUserDirs("#XDG_DOWNLOAD_DIR=\"$HOME/Old\"", "XDG_DOWNLOAD_DIR", "/home/camille"));
    }

    [Fact]
    public void On_macOS_the_app_moves_whole()
    {
        var item = DownloadsRelocation.ProgramItem(string.Join('/', "", "Users", "camille", "Downloads", "Backspace.app", "Contents", "MacOS", "Backspace"));
        Assert.Equal("Backspace.app", Path.GetFileName(item));
        Assert.Equal("Downloads", Path.GetFileName(Path.GetDirectoryName(item)));
        // Elsewhere, the program itself moves.
        var exe = Path.Combine(Path.GetTempPath(), "Downloads", "Backspace.exe");
        Assert.Equal(exe, DownloadsRelocation.ProgramItem(exe));
    }

    /// <summary>The program as this system ships it, made in <paramref name="folder"/>.</summary>
    private static string MakeProgram(string folder)
    {
        Directory.CreateDirectory(folder);
        if (OperatingSystem.IsMacOS())
        {
            var app = Path.Combine(folder, "Backspace.app");
            Directory.CreateDirectory(Path.Combine(app, "Contents", "MacOS"));
            File.WriteAllText(Path.Combine(app, "Contents", "MacOS", "Backspace"), "program");
            File.WriteAllText(Path.Combine(app, "Contents", "Info.plist"), "<plist/>");
            return app;
        }
        var program = Path.Combine(folder, OperatingSystem.IsWindows() ? "Backspace.exe" : "Backspace");
        File.WriteAllText(program, "program");
        return program;
    }

    [Fact]
    public void The_move_brings_the_settings_and_removes_only_the_old_program()
    {
        var root = Directory.CreateTempSubdirectory("backspace-u301-").FullName;
        var previous = Environment.GetEnvironmentVariable(DownloadsRelocation.ProfileVariable);
        Environment.SetEnvironmentVariable(DownloadsRelocation.ProfileVariable, root);
        try
        {
            var downloads = Path.Combine(root, "Downloads");
            var unzipped = Path.Combine(downloads, "Backspace-1.1.86");
            var old = MakeProgram(unzipped);
            Assert.True(DownloadsRelocation.IsProgram(old));
            File.WriteAllText(Path.Combine(downloads, "holiday.jpg"), "someone else's file");
            var oldConfig = Directory.CreateDirectory(Path.Combine(unzipped, AppPaths.AppFolderName)).FullName;
            File.WriteAllText(Path.Combine(oldConfig, "config.json"), """{"backups":[],"preferences":{"downloadsMoveAnswered":true}}""");
            Directory.CreateDirectory(Path.Combine(oldConfig, "logs"));
            File.WriteAllText(Path.Combine(oldConfig, "logs", "app.log"), "first run");
            Assert.True(DownloadsRelocation.ShouldOffer(unzipped, answered: false));

            var here = Path.Combine(root, "Documents", "Backspace");
            Assert.Equal(here, DownloadsRelocation.Recommended());
            MakeProgram(here);
            // What the new copy created as it started is replaced.
            Directory.CreateDirectory(Path.Combine(here, AppPaths.AppFolderName, "logs"));

            DownloadsRelocation.Complete(old, here);

            Assert.Contains("downloadsMoveAnswered", File.ReadAllText(Path.Combine(here, AppPaths.AppFolderName, "config.json")));
            Assert.Equal("first run", File.ReadAllText(Path.Combine(here, AppPaths.AppFolderName, "logs", "app.log")));
            Assert.False(File.Exists(old) || Directory.Exists(old));
            Assert.False(Directory.Exists(unzipped)); // Its folder, now empty.
            Assert.True(File.Exists(Path.Combine(downloads, "holiday.jpg")));
            Assert.True(Directory.Exists(downloads));
        }
        finally
        {
            Environment.SetEnvironmentVariable(DownloadsRelocation.ProfileVariable, previous);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Nothing_moves_from_outside_Downloads_or_over_existing_backups()
    {
        var root = Directory.CreateTempSubdirectory("backspace-u301-").FullName;
        var previous = Environment.GetEnvironmentVariable(DownloadsRelocation.ProfileVariable);
        Environment.SetEnvironmentVariable(DownloadsRelocation.ProfileVariable, root);
        try
        {
            var here = Path.Combine(root, "Documents", "Backspace");
            MakeProgram(here);
            // A program outside Downloads is never deleted.
            var elsewhere = MakeProgram(Path.Combine(root, "Desktop"));
            Assert.Throws<IOException>(() => DownloadsRelocation.Complete(elsewhere, here));
            Assert.True(File.Exists(elsewhere) || Directory.Exists(elsewhere));
            // Settings with backups in the new folder are never replaced.
            var old = MakeProgram(Path.Combine(root, "Downloads"));
            Directory.CreateDirectory(Path.Combine(root, "Downloads", AppPaths.AppFolderName));
            Directory.CreateDirectory(Path.Combine(here, AppPaths.AppFolderName));
            File.WriteAllText(Path.Combine(here, AppPaths.AppFolderName, "config.json"), """{"backups":[{"name":"local_c"}]}""");
            Assert.True(DownloadsRelocation.HasSettings(here));
            Assert.Throws<IOException>(() => DownloadsRelocation.Complete(old, here));
            Assert.True(File.Exists(old) || Directory.Exists(old));
            Assert.Contains("local_c", File.ReadAllText(Path.Combine(here, AppPaths.AppFolderName, "config.json")));
            // A Backspace with backups in Downloads is not offered the move.
            var kept = Path.Combine(root, "Downloads", "Kept", AppPaths.AppFolderName);
            Directory.CreateDirectory(kept);
            File.WriteAllText(Path.Combine(kept, "config.json"), """{"backups":[{"name":"local_c"}]}""");
            Assert.False(DownloadsRelocation.ShouldOffer(Path.GetDirectoryName(kept)!, answered: false));
            File.WriteAllText(Path.Combine(kept, "config.json"), """{"backups":[]}""");
            Assert.True(DownloadsRelocation.ShouldOffer(Path.GetDirectoryName(kept)!, answered: false));
        }
        finally
        {
            Environment.SetEnvironmentVariable(DownloadsRelocation.ProfileVariable, previous);
            Directory.Delete(root, recursive: true);
        }
    }
}
