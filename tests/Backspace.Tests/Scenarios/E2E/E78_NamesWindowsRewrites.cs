using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Scenarios.E2E;

/// <summary>
/// U368 (owner, 10 December 2026): a restore check of every file failed after
/// 1h 43m with "Snapshot path escapes the verification folder", for the whole
/// of Documents. A file named "nul" did that: programs still create one (a
/// script's "> nul" run by a Unix-style shell writes it), and the official
/// restic on Windows saves it as Windows' null device, without its contents;
/// it also reads "notes." as "notes" and "..." as its parent folder. U369
/// (owner, 11 December 2026: "definitely a huge bug"): Backspace's restic
/// (patch 0007) keeps every such name as written. With the real restic, files
/// with those names are backed up with their contents and the check of every
/// file restores and compares each one, on every system.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class E78_NamesWindowsRewrites(ITestOutputHelper output) : BackupE2EBase(output)
{
    protected override string ScenarioName => "E78-names-windows-rewrites";
    [AvaloniaFact] public Task Run_E78() => Run();

    /// <summary>The path as it is, without Windows rewriting its names.</summary>
    private static string Literal(string path) => OperatingSystem.IsWindows() ? @"\\?\" + path : path;

    protected override async Task RunE2EAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var ct = deadline.Token;
        var windows = OperatingSystem.IsWindows();
        // Windows on ARM still runs the official restic, which changes these names.
        var officialRestic = windows && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        var source = Path.Combine(ctx.SourcesDir, "Documents");
        var files = new (string Relative, string Text)[]
        {
            ("scripts/nul", "written by a script's > nul"),
            ("scripts/run.cmd", "@echo off"),
            ("letters/invoice.txt", "Total: 1200 EUR"),
            ("plain.txt", "an ordinary file"),
            ("notes", "notes without a dot"),
            ("notes.", "notes with a final dot"),
            ("draft ", "a draft with a final space"),
            ("CON", "a file named CON"),
            ("aux.txt", "a file named aux.txt"),
            (".../inside.txt", "in a folder named ..."),
            ("folder./a.txt", "in a folder whose name ends with a dot"),
        };
        var stamp = DateTime.UtcNow.AddDays(-2);
        foreach (var (relative, text) in files)
        {
            var path = Literal(Path.Combine(source, relative.Replace('/', Path.DirectorySeparatorChar)));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            File.SetLastWriteTimeUtc(path, stamp);
        }

        var destination = new Destination { Name = "Disk", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("repository"),
            Encrypted = true, StoragePasswordRef = ServiceLocator.Secrets.PutNew("e78", Guid.NewGuid().ToString("N")) };
        var check = new BackupCheck { Kind = CheckKind.TestRestore, SamplePercent = 100, MaximumBytes = 0, CompareOriginals = true,
            Schedule = new() { Frequency = ScheduleFrequency.Monthly } };
        // Its own name: "Documents" would share the activity history other scenarios read.
        var backup = new Backup { Name = "Scripts and notes", SourcePaths = { source }, UseVss = false, VssDisabledAcknowledged = true,
            AbortOnMeteredNetwork = false, PruneSchedule = new(), Checks = { check },
            Targets = { new BackupTarget { DestinationId = destination.Id, StorageName = "default" } } };
        ServiceLocator.Config.Update(c => { c.Destinations.Add(destination); c.Backups.Add(backup); });
        var backedUp = await ServiceLocator.Orchestrator.RunBackupAsync(ServiceLocator.Config.Current.Backups.Single(), ct);
        var backupLog = File.ReadAllText(backedUp.LogPath);
        ctx.Report.RecordNote("Backup", $"{backedUp.Status}: {backedUp.Summary}");
        if (officialRestic)
        {
            // What 1.6.5 does with the official restic: the backup names the file.
            Assert.True(backedUp.Status == BackupRunStatus.Warning, backupLog);
            Assert.Contains($"[backspace] The contents of {Path.Combine(source, "scripts", "nul")} are not in the backup", backupLog);
            return;
        }
        Assert.True(backedUp.Status == BackupRunStatus.Success, backedUp.Status + "\n" + backupLog);
        Assert.DoesNotContain("The contents of", backupLog);

        // Every file is in the snapshot under its own name, as a file, with its contents' size.
        var revision = (await ServiceLocator.Revisions.ListRevisionsAsync(backup, source, destination, "default", ct)).First();
        var listed = await fixture.Engine.ListSnapshotFilesAsync(backup, source, destination, "default", revision.Number, ct, revision.SnapshotId);
        foreach (var (relative, text) in files)
        {
            var entry = Assert.Single(listed, f => f.Path == relative);
            Assert.Null(entry.Special);
            Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(text), entry.SizeBytes);
        }
        Assert.Equal(files.Length, listed.Count);
        ctx.Report.RecordNote("Snapshot", string.Join(" · ", listed.Select(f => $"\"{f.Path}\" {f.SizeBytes} B")));

        // The check of every file restores each one and compares it with its original.
        var saved = ServiceLocator.Config.Current.Backups.Single();
        var run = await ServiceLocator.Orchestrator.RunCheckAsync(saved, saved.Checks.Single(), ct);
        Assert.False(string.IsNullOrEmpty(run.LogPath), $"{run.Status}: {run.Summary} {string.Join(" | ", run.Errors)}");
        var log = File.ReadAllText(run.LogPath);
        Assert.True(run.Status == BackupRunStatus.Success, run.Summary + "\n" + log);
        Assert.DoesNotContain("escapes", log);
        foreach (var (relative, _) in files)
            Assert.Contains($"[file] OK · Disk / {relative}", log);
        ctx.Report.RecordNote("Restore check of every file", $"{run.Summary} Each of the {files.Length} files was restored under its own name and compared with its original: OK.");

        // A restore to another folder, as Restore files does: same names, same contents.
        var target = ctx.MakeLocalDestination("restored");
        var restored = await ServiceLocator.Restore.RunAsync(new RestoreRequest
        {
            Backup = saved, SourcePath = source, Destination = destination, StorageName = "default",
            Revision = revision.Number, SnapshotId = revision.SnapshotId,
            Files = files.Select(f => f.Relative).ToList(), TargetPath = target, Overwrite = true, PreserveStructure = true, Threads = 2,
        }, ct);
        Assert.True(restored.TerminalStatus == RestoreTerminalStatus.Success, $"{restored.TerminalStatus}: {restored.ErrorMessage}");
        foreach (var (relative, text) in files)
        {
            var path = Literal(Path.Combine(target, relative.Replace('/', Path.DirectorySeparatorChar)));
            Assert.True(File.Exists(path), path);
            Assert.Equal(text, File.ReadAllText(path));
        }
        var notes = Literal(Path.Combine(target, "notes"));
        Assert.Equal("notes without a dot", File.ReadAllText(notes)); // not overwritten by "notes."
        ctx.Report.RecordNote("Restore to another folder", $"All {files.Length} files restored with their names and contents.");
    }
}
