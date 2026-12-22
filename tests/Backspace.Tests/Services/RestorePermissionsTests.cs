using System;
using System.IO;
using Backspace.Models;
using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U432 (owner, 19 December 2026): <c>Backspace --restore local_c
/// --to D:\Notes\claude-restore-2026-12-19 --path Users/sam/.claude/...</c>
/// restored all 632 files (2.4 GB) into its temporary folder, then failed:
/// the command kept the saved permissions, so the copy of C:\Users above the
/// files got C:\Users' own (read-only for the person), restic could not set
/// its date, and Backspace threw every file away and left an empty folder only
/// an administrator can remove. The first try, with the path written in full
/// (C:\Users\sam\...), was refused as an "Unsafe snapshot path".</summary>
public sealed class RestorePermissionsTests
{
    /// <summary>U438: --restore without --snapshot took the first destination's
    /// latest, days old when that drive had been away, though another had
    /// yesterday's.</summary>
    [Fact]
    public void The_command_line_restores_the_newest_snapshot_of_all_destinations()
    {
        var at = new DateTime(2026, 12, 20, 20, 0, 0, DateTimeKind.Utc);
        var (drive, cloud) = (new Destination { Name = "Drive" }, new Destination { Name = "Cloud" });
        Assert.Same(cloud, AgentCommands.NewestOf([(drive, "a", new RevisionSummary(3, at.AddDays(-9), 0, 0)), (cloud, "b", new RevisionSummary(12, at, 0, 0))]).Destination);
        // One run's snapshots, minutes apart: the destination listed first.
        var same = AgentCommands.NewestOf([(drive, "a", new RevisionSummary(13, at.AddMinutes(-20), 0, 0)), (cloud, "b", new RevisionSummary(12, at, 0, 0))]);
        Assert.Same(drive, same.Destination);
        Assert.Equal(13, same.Revision.Number);
        Assert.Null(AgentCommands.NewestOf([]).Destination);
    }

    private static readonly string Source = OperatingSystem.IsWindows() ? @"C:\" : "/";

    private static RestoreRequest Request(params string[] paths) => AgentCommands.RestoreRequestFor(
        new Backup { Name = "local_c" }, Source,
        new Destination { Name = "Local", Kind = DestinationKind.LocalFolder, PathOrSubpath = Path.GetTempPath() },
        "default", new RevisionSummary(41, DateTime.UtcNow, 0, 0) { SnapshotId = new string('9', 64) }, paths,
        OperatingSystem.IsWindows() ? @"D:\restored" : "/tmp/restored", overwrite: false);

    [Fact]
    public void A_command_restore_takes_the_permissions_of_the_folder_it_goes_to()
    {
        // The window keeps the saved permissions only in the original place on
        // the computer that made the backup; a command never restores there.
        var request = Request("Users/sam/.claude/projects/c--Users-sam-Dropbox-Notes");
        Assert.True(request.FolderPermissions);
        Assert.Equal(new[] { "Users/sam/.claude/projects/c--Users-sam-Dropbox-Notes" }, request.IncludePatterns);
        Assert.Equal(new[] { "" }, Request().IncludePatterns);
        Assert.True(Request().FolderPermissions);
        // And that reaches restic: patch 0004 reads this variable.
        var start = ResticEngine.BuildStreamingRestoreStartInfo("restic", new ResticRepository("C:/review/repo", "x", [], []),
            "snapshot:/C", "out", null, request.FolderPermissions);
        Assert.Equal("1", start.Environment[ResticEngine.SkipSecurityDescriptorsVariable]);
    }

    [Fact]
    public void A_path_written_in_full_is_the_same_path_inside_the_source()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("Users/sam/.claude/projects/c--Users-sam-Dropbox-Notes",
                AgentCommands.PathInSource(@"C:\Users\sam\.claude\projects\c--Users-sam-Dropbox-Notes", @"C:\"));
            Assert.Equal("letters/to-the-bank.txt", AgentCommands.PathInSource(@"C:\Users\me\letters\to-the-bank.txt", @"C:\Users\me"));
            Assert.Equal("", AgentCommands.PathInSource(@"C:\Users\me", @"C:\Users\me"));
            // Another drive is not inside the source: said, not "Unsafe snapshot path".
            var refused = Assert.ThrowsAny<Exception>(() => AgentCommands.PathInSource(@"D:\notes", @"C:\Users\me"));
            Assert.Contains("is not inside the source", refused.Message);
            Assert.ThrowsAny<Exception>(() => AgentCommands.PathInSource(@"C:\Users\other\notes", @"C:\Users\me"));
        }
        else
        {
            Assert.Equal("letters/to-the-bank.txt", AgentCommands.PathInSource("/home/me/letters/to-the-bank.txt", "/home/me"));
            // Elsewhere a leading slash still means inside the source, as before.
            Assert.Equal("letters/to-the-bank.txt", AgentCommands.PathInSource("/letters/to-the-bank.txt", "/home/me"));
        }
        // Relative to the source, as before, with either slash.
        Assert.Equal("letters/to-the-bank.txt", AgentCommands.PathInSource("letters/to-the-bank.txt", Source));
        // Elsewhere a backslash is part of a name.
        Assert.Equal(OperatingSystem.IsWindows() ? "letters/to-the-bank.txt" : "letters\\to-the-bank.txt",
            AgentCommands.PathInSource("/letters\\to-the-bank.txt/", Source));
    }

    [Fact]
    public void Only_a_folders_details_failing_keeps_the_files()
    {
        var staging = Path.Combine(Path.GetTempPath(), "backspace-u432-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(staging, "Users", "sam", "notes"));
        File.WriteAllText(Path.Combine(staging, "Users", "sam", "notes", "a.txt"), "a");
        try
        {
            // restic's own lines, as in the log of 19 December 2026.
            var users = "{\"message_type\":\"error\",\"error\":{\"message\":\"failed to restore timestamp of \\\"D:\\\\\\\\x\\\\\\\\Users\\\": Access is denied.\"},\"during\":\"restore\",\"item\":\"" + (OperatingSystem.IsWindows() ? "\\\\" : "/") + "Users\"}";
            var sam = "{\"message_type\":\"error\",\"error\":{\"message\":\"failed to restore timestamp\"},\"during\":\"restore\",\"item\":\"/Users/sam\"}";
            var summary = "{\"message_type\":\"summary\",\"total_files\":632,\"files_restored\":635,\"total_bytes\":10,\"bytes_restored\":10}";
            Assert.Equal(new[] { "Users" }, ResticEngine.FolderDetailErrors(users + "\n" + summary, staging, 1));
            Assert.Equal(new[] { "Users", "Users/sam" }, ResticEngine.FolderDetailErrors(users + "\n" + sam + "\n" + summary, staging, 2));
            Assert.Equal("Every file was restored. The date or permissions of a folder above them could not be set: "
                + Path.Combine("Users") + ".", ResticEngine.FolderDetailsMessage(["Users"]));

            // Not only folders: the files are not taken as whole.
            var file = "{\"message_type\":\"error\",\"error\":{\"message\":\"read: Access is denied.\"},\"during\":\"restore\",\"item\":\"/Users/sam/notes/a.txt\"}";
            Assert.Empty(ResticEngine.FolderDetailErrors(users + "\n" + file, staging, 2));
            // A folder that is not there (it could not be made).
            var missing = "{\"message_type\":\"error\",\"error\":{\"message\":\"mkdir: denied\"},\"during\":\"restore\",\"item\":\"/Users/other\"}";
            Assert.Empty(ResticEngine.FolderDetailErrors(missing, staging, 1));
            // An error naming nothing (the repository failed).
            Assert.Empty(ResticEngine.FolderDetailErrors("{\"message_type\":\"error\",\"error\":{\"message\":\"Load: 500\"}}", staging, 1));
            // More errors than the bounded tail still holds: unknown ones are not assumed harmless.
            Assert.Empty(ResticEngine.FolderDetailErrors(users, staging, 2));
            // A name climbing out of the staging folder.
            Assert.Empty(ResticEngine.FolderDetailErrors("{\"message_type\":\"error\",\"error\":{\"message\":\"x\"},\"item\":\"/../..\"}", staging, 1));
            Assert.Empty(ResticEngine.FolderDetailErrors(summary, staging, 0));
        }
        finally { Directory.Delete(staging, recursive: true); }
    }

    [Fact]
    public void Every_error_is_counted_also_past_the_bounded_tail()
    {
        var output = new StreamingRestoreProcess.OutputSummary();
        for (var n = 0; n < 2000; n++)
            output.Accept("{\"message_type\":\"error\",\"error\":{\"message\":\"failed to restore timestamp\"},\"item\":\"/folder-" + n + "\"}");
        Assert.Equal(2000, output.ErrorCount);
        Assert.True(output.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length < 2000);
    }
}
