using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// U438: erasing a backup, or keeping only its latest revision, ran restic
/// three times for each revision and freed the space once per source, each
/// time reading the whole repository's index. Now the revisions of a source
/// go together, and their space is freed once.
/// </summary>
public sealed class RemoveSnapshotsTests
{
    private static long StoredBytes(ResticRig rig) =>
        new DirectoryInfo(Path.Combine(rig.Destination.PathOrSubpath, "data")).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);

    private static void NewContents(string folder)
    {
        for (var i = 0; i < 4; i++) File.WriteAllBytes(Path.Combine(folder, $"file{i}.bin"), RandomNumberGenerator.GetBytes(64 * 1024));
    }

    [Fact]
    public async Task Erasing_removes_a_sources_revisions_together_and_frees_their_space_once()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var rig = new ResticRig("erase-together", NewContents);
        var second = rig.Workspace.Sub("second");
        rig.Backup.SourcePaths.Add(second);
        for (var revision = 0; revision < 2; revision++)
        {
            NewContents(rig.Source); NewContents(second);
            await rig.BackUpAsync(ct);
            Assert.Equal(BackupRunStatus.Success, (await rig.Engine.BackupPruneCheckAsync(rig.Backup, second, rig.Destination, "default", ct)).Status);
        }
        var stored = StoredBytes(rig);
        rig.Commands.Clear();

        var report = await new StorageCleaner(new ConfigStore(), rig.Secrets, rig.Engine)
            .EraseBackupFromDestinationAsync(rig.Backup, rig.Destination, "default", ct);

        Assert.Empty(report.Errors);
        Assert.Equal(4, report.DeletedSnapshotIds.Count);
        Assert.All(rig.Ran("forget"), run => Assert.Equal(3, run.Command.Arguments.Count)); // forget and both revisions
        Assert.Equal(2, rig.Ran("forget").Length);
        Assert.Single(rig.Ran("prune"));
        Assert.Contains("[]", (await rig.ResticAsync("snapshots", "--json")).Output.Replace("null", "[]"));
        Assert.True(StoredBytes(rig) < stored / 4, $"{stored:N0} bytes before, {StoredBytes(rig):N0} after");
        Assert.False(MaintenanceRecords.SpaceToFree(ResticEngine.MakeRepoId(rig.Destination, "default"), ct));
    }

    /// <summary>The destination went away after the revisions were removed and
    /// before their space was freed: erasing again said there was nothing to
    /// remove, and the space stayed used.</summary>
    [Fact]
    public async Task Erasing_again_frees_the_space_an_interrupted_erase_left()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var rig = new ResticRig("erase-again", NewContents);
        var id = await rig.BackUpAsync(ct);
        await rig.Engine.RemoveSnapshotsAsync(rig.Backup, rig.Source, rig.Destination, "default", [id], ct);
        var repository = ResticEngine.MakeRepoId(rig.Destination, "default");
        Assert.True(MaintenanceRecords.SpaceToFree(repository, ct));
        var stored = StoredBytes(rig);
        var cleaner = new StorageCleaner(new ConfigStore(), rig.Secrets, rig.Engine);

        var report = await cleaner.EraseBackupFromDestinationAsync(rig.Backup, rig.Destination, "default", ct);
        Assert.Empty(report.Errors);
        Assert.Empty(report.DeletedSnapshotIds);
        Assert.Single(rig.Ran("prune"));
        Assert.True(StoredBytes(rig) < stored / 4, $"{stored:N0} bytes before, {StoredBytes(rig):N0} after");

        // Nothing left to free: the repository is not read for nothing.
        await cleaner.EraseBackupFromDestinationAsync(rig.Backup, rig.Destination, "default", ct);
        Assert.Single(rig.Ran("prune"));
    }

    [Fact]
    public async Task Keeping_only_the_latest_revision_of_every_backup_frees_the_space_once()
    {
        var ct = TestContext.Current.CancellationToken;
        using var workspace = new TempWorkspace("keep-latest");
        var engine = new InMemoryBackupEngine();
        var destination = new Destination { Name = "Disk", Kind = DestinationKind.LocalFolder, PathOrSubpath = workspace.Sub("disk") };
        var backups = new[] { "Documents", "Photos" }.Select(name => new Backup
        {
            Name = name, SourcePaths = { workspace.Sub(name + "-1"), workspace.Sub(name + "-2") },
            Targets = { new BackupTarget { DestinationId = destination.Id, StorageName = "default" } },
        }).ToList();
        foreach (var backup in backups)
            foreach (var source in backup.SourcePaths)
                for (var i = 0; i < 2; i++) await engine.BackupPruneCheckAsync(backup, source, destination, "default", ct);
        var said = new System.Collections.Generic.List<string>();

        var failures = await DestinationsViewModel.PruneEveryBackupAsync(destination, backups, engine, new Said(said), ct);
        Assert.Empty(failures);
        Assert.Equal(4, engine.Calls.Count(c => c.StartsWith("PruneToLatest(", StringComparison.Ordinal)));
        Assert.Single(engine.Calls, c => c.StartsWith("PruneExhaustive(", StringComparison.Ordinal));
        Assert.Equal("Freeing space no remaining snapshot needs…", said[^1]);

        // Only the latest is there: nothing to free.
        await DestinationsViewModel.PruneEveryBackupAsync(destination, backups, engine, new Said(said), ct);
        Assert.Single(engine.Calls, c => c.StartsWith("PruneExhaustive(", StringComparison.Ordinal));
    }

    private sealed class Said(System.Collections.Generic.List<string> texts) : IProgress<string>
    {
        public void Report(string value) => texts.Add(value);
    }
}
