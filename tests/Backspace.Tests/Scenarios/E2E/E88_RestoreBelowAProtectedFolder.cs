using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.Scenarios.E2E;

/// <summary>U432 (owner, 19 December 2026), as it happened: a backup of the
/// whole of C:\, and a restore of a folder under C:\Users\me to another folder.
/// The temporary copy of C:\Users above the files got the permissions saved
/// with C:\Users, which let its users read it but not change it: restic could
/// not set its date, Backspace threw away every restored file and left an
/// empty folder only an administrator could remove. Both ways in: the command
/// (<c>Backspace --restore ... --path C:\Users\me\...</c>, the path in full),
/// and the window with Keep the files' permissions ticked.
///
/// Windows only: saved security descriptors are Windows'. Without
/// administrator rights, as the owner's agent ran, it fails without the fix;
/// as an administrator (GitHub's runners) it passes either way.</summary>
[Collection(ScenarioCollection.Name)]
public sealed class E88_RestoreBelowAProtectedFolder : BackupE2EBase
{
    public E88_RestoreBelowAProtectedFolder(ITestOutputHelper output) : base(output) { }
    protected override string ScenarioName => "E88-restore-below-a-protected-folder";
    [AvaloniaFact] public Task Run_E88() => Run();

    protected override async Task RunE2EAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        if (!OperatingSystem.IsWindows()) return;
        var ct = CancellationToken.None;
        var me = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var users = Path.GetDirectoryName(me)!;
        var drive = Path.GetPathRoot(me)!;
        var protectedParent = !RestoreViewModel.CanWriteInto(users);
        var notes = new System.Text.StringBuilder("# E88: restoring below a folder this account may only read (U432)\n\n");
        void Note(string line) { Output.WriteLine(line); notes.AppendLine("- " + line); }
        Note($"{users} {(protectedParent ? "lets this account read it but not change it, as for the owner" : "is writable here (an administrator): the test passes either way")}.");

        // A small folder of this account's own, under the profile.
        var folder = Path.Combine(me, "backspace-e88-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(folder, "sessions"));
        File.WriteAllText(Path.Combine(folder, "sessions", "a.jsonl"), "first session");
        File.WriteAllText(Path.Combine(folder, "b.txt"), "second");
        try
        {
            var dest = new Destination { Name = "E88 local", Kind = DestinationKind.LocalFolder,
                PathOrSubpath = ctx.MakeLocalDestination("e88"), Encrypted = true,
                StoragePasswordRef = ServiceLocator.Secrets.PutNew("e88", $"e88-{Guid.NewGuid():N}") };
            // The whole drive, as local_c, but only this folder read: each
            // level's other entries are left out, then the next level let in.
            static string Top(string path) => RuleTop.Of(path);
            var backup = new Backup
            {
                Name = "Whole drive (E88)",
                SourcePaths = { drive },
                FiltersText = string.Join("\n", Top(drive.TrimEnd('\\')) + "/*", "!" + Top(users), Top(users) + "/*",
                    "!" + Top(me), Top(me) + "/*", "!" + Top(folder)),
                UseVss = false, VssDisabledAcknowledged = true,
                PruneSchedule = new BackupSchedule(), CheckSchedule = new BackupSchedule(),
                Targets = { new BackupTarget { DestinationId = dest.Id, StorageName = "default" } },
            };
            ServiceLocator.Config.Update(c => { c.Destinations.Add(dest); c.Backups.Add(backup); });
            var run = await fixture.Engine.BackupPruneCheckAsync(backup, drive, dest, "default", ct);
            Assert.True(run.Status is BackupRunStatus.Success or BackupRunStatus.Warning, $"backup ended {run.Status}: {string.Join(" | ", run.Errors)}");
            var revision = (await fixture.Engine.ListSnapshotsAsync(backup, drive, dest, "default", ct)).OrderByDescending(r => r.CreatedUtc).First();

            // 1. The command, the path written in full.
            var byCommand = ctx.MakeRestoreTarget("by-command");
            var output = new StringWriter();
            var code = await Task.Run(() => AgentCommands.RunAsync(
                ["--restore", backup.Name, "--to", byCommand, "--snapshot", revision.SnapshotId![..8], "--path", folder],
                new StringReader(""), output, ct, new StringWriter()));
            var answer = (JsonObject)JsonNode.Parse(output.ToString())!;
            Note("Backspace --restore answered: " + answer.ToJsonString());
            Assert.Equal(0, code);
            Assert.Equal("Success", answer["status"]!.GetValue<string>());
            var relative = Path.GetRelativePath(drive, folder);
            Assert.Equal("first session", File.ReadAllText(Path.Combine(byCommand, relative, "sessions", "a.jsonl")));
            Assert.Equal("second", File.ReadAllText(Path.Combine(byCommand, relative, "b.txt")));
            Assert.Empty(Directory.GetDirectories(byCommand, ".backspace-restore-*"));

            // 2. The window's way, keeping the saved permissions: the files
            // keep theirs, and nothing is left behind.
            var keeping = ctx.MakeRestoreTarget("keeping-permissions");
            var kept = await fixture.Engine.RestoreFilesAsync(backup, drive, dest, "default", revision.Number,
                [relative.Replace('\\', '/')], keeping, null, ct, expectedSnapshotId: revision.SnapshotId,
                preserveStructure: true, folderPermissions: false);
            Note($"Keeping the saved permissions: {kept.Status}, {kept.FilesRestored} of {kept.TotalFiles} files. {kept.ErrorMessage}");
            Assert.Equal(RestoreTerminalStatus.Success, kept.Status);
            Assert.Equal(2, kept.FilesRestored);
            Assert.Equal("first session", File.ReadAllText(Path.Combine(keeping, relative, "sessions", "a.jsonl")));
            Note($"Restored: {Path.Combine(byCommand, relative, "sessions", "a.jsonl")} and {Path.Combine(keeping, relative, "sessions", "a.jsonl")}; no temporary folder left in either.");
            var report = Path.Combine(Path.GetDirectoryName(ctx.ScreenshotsDir)!, "restore-below-a-protected-folder.md");
            Directory.CreateDirectory(Path.GetDirectoryName(report)!);
            File.WriteAllText(report, notes.ToString());
            Assert.Empty(Directory.GetDirectories(keeping, ".backspace-restore-*"));
            // The folders made here are this account's to remove, as any.
            Directory.Delete(Path.Combine(keeping, relative.Split(Path.DirectorySeparatorChar)[0]), recursive: true);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
