using System;
using System.IO;
using System.Linq;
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
/// of Documents. A file named "nul" does that: programs still create one (a
/// script's "> nul" run by a Unix-style shell writes it), and restic on
/// Windows saves it as Windows' null device, without its contents. The check
/// then read its path the ordinary way, which Windows turns into the device.
/// With the real restic: the check of every file runs to its end, compares the
/// other files, and names "nul" as a file whose contents are not in the backup
/// (on Windows; elsewhere "nul" is an ordinary name and passes).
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
        var source = Path.Combine(ctx.SourcesDir, "Documents");
        var files = new (string Relative, string Text)[]
        {
            ("scripts/nul", "written by a script's > nul"),
            ("scripts/run.cmd", "@echo off"),
            ("letters/invoice.txt", "Total: 1200 EUR"),
            ("plain.txt", "an ordinary file"),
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
        var backup = new Backup { Name = "Documents", SourcePaths = { source }, UseVss = false, VssDisabledAcknowledged = true,
            AbortOnMeteredNetwork = false, PruneSchedule = new(), Checks = { check },
            Targets = { new BackupTarget { DestinationId = destination.Id, StorageName = "default" } } };
        ServiceLocator.Config.Update(c => { c.Destinations.Add(destination); c.Backups.Add(backup); });
        var backedUp = await ServiceLocator.Orchestrator.RunBackupAsync(ServiceLocator.Config.Current.Backups.Single(), ct);
        // The backup says the file's contents were not saved, and which file.
        Assert.True((windows ? BackupRunStatus.Warning : BackupRunStatus.Success) == backedUp.Status, backedUp.Status + "\n" + File.ReadAllText(backedUp.LogPath));
        var backupLog = File.ReadAllText(backedUp.LogPath);
        if (windows) Assert.Contains($"[backspace] The contents of {Path.Combine(source, "scripts", "nul")} are not in the backup: its name is one Windows keeps for a device", backupLog);
        ctx.Report.RecordNote("Backup", $"{backedUp.Status}: {backedUp.Summary} " + string.Join(" ", backupLog.Split('\n').Where(l => l.Contains("The contents of")).Select(l => l.Trim())));

        var revision = (await ServiceLocator.Revisions.ListRevisionsAsync(backup, source, destination, "default", ct)).First();
        var listed = await fixture.Engine.ListSnapshotFilesAsync(backup, source, destination, "default", revision.Number, ct, revision.SnapshotId);
        var nul = Assert.Single(listed, f => f.Path == "scripts/nul");
        // The owner's case: restic on Windows saved the file as the null device.
        Assert.Equal(windows ? "chardev" : null, nul.Special);

        var saved = ServiceLocator.Config.Current.Backups.Single();
        var run = await ServiceLocator.Orchestrator.RunCheckAsync(saved, saved.Checks.Single(), ct);
        Assert.False(string.IsNullOrEmpty(run.LogPath), $"{run.Status}: {run.Summary} {string.Join(" | ", run.Errors)}");
        var log = File.ReadAllText(run.LogPath);
        Assert.DoesNotContain("escapes", log);
        foreach (var other in new[] { "scripts/run.cmd", "letters/invoice.txt", "plain.txt" })
            Assert.Contains($"[file] OK · Disk / {other}", log);
        if (windows)
        {
            Assert.True(run.Status == BackupRunStatus.Failed, run.Summary + "\n" + log);
            Assert.Contains("=== 1 file failed the check ===", log);
            Assert.Contains("The backup has no contents for this file: restic saved it as a device, not as a file.", log);
            Assert.Contains("scripts/nul", run.Summary);
            ctx.Report.RecordNote("Restore check of every file", $"{run.Summary} The check ran to its end: the 3 other files were compared and passed, and \"nul\" is named as a file whose contents restic did not save (it saved Windows' null device instead).");
        }
        else
        {
            Assert.True(run.Status == BackupRunStatus.Success, run.Summary + "\n" + log);
            Assert.Contains("[file] OK · Disk / scripts/nul", log);
            ctx.Report.RecordNote("Restore check of every file", $"{run.Summary} Here \"nul\" is an ordinary name: saved, restored and compared like any file.");
        }
    }
}
