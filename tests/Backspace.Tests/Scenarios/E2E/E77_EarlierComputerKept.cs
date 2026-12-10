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
/// U355 part 2 and U367, with the bundled restic. A computer takes over a
/// backup with "Make this my computer": Photos is on this computer too, Docs
/// is replaced by the same folder in this account (Docs here). The keep
/// settings keep only the latest backup.
/// <list type="bullet">
/// <item>While the earlier computer's backups are kept: its last backup of
/// Photos stays beside this computer's new one; its backup of Docs stays
/// (before U367 the next cleanup removed it) and restores, through its own path.</item>
/// <item>After the date: the keep settings decide for Photos (1 left), and
/// Docs' old backups are removed like any folder taken out of a backup.</item>
/// </list>
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class E77_EarlierComputerKept : BackupE2EBase
{
    public E77_EarlierComputerKept(ITestOutputHelper output) : base(output) { }
    protected override string ScenarioName => "E77-earlier-computer-kept";
    [AvaloniaFact] public async Task Run_E77() => await Run();

    protected override async Task RunE2EAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var ct = deadline.Token;
        var photos = Path.Combine(ctx.SourcesDir, "Photos");
        var oldDocs = Path.Combine(ctx.SourcesDir, "old-account", "Docs");
        var newDocs = Path.Combine(ctx.SourcesDir, "new-account", "Docs");
        Directory.CreateDirectory(photos); Directory.CreateDirectory(oldDocs); Directory.CreateDirectory(newDocs);
        File.WriteAllText(Path.Combine(photos, "a.jpg"), "photo a");
        File.WriteAllText(Path.Combine(oldDocs, "letter.txt"), "the old computer's letter");
        File.WriteAllText(Path.Combine(newDocs, "notes.txt"), "this computer's notes");

        var destination = new Destination { Name = "Disk", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("repository"),
            Encrypted = true, StoragePasswordRef = ServiceLocator.Secrets.PutNew("e77", Guid.NewGuid().ToString("N")) };
        var backup = new Backup { Name = "Pictures and papers", SourcePaths = { photos, oldDocs }, UseVss = false, VssDisabledAcknowledged = true,
            KeepPolicy = "1", CheckSchedule = new BackupSchedule(),
            Targets = { new BackupTarget { DestinationId = destination.Id, StorageName = "default" } } };
        ServiceLocator.Config.Update(c => { c.Destinations.Add(destination); c.Backups.Add(backup); });
        var lines = new System.Collections.Generic.List<string>();
        void Heard(string line) { lock (lines) lines.Add(line); }
        async Task<RunRecord> BackUp(string source)
        {
            fixture.Engine.LineWritten += Heard;
            try { return await fixture.Engine.BackupPruneCheckAsync(backup, source, destination, "default", ct); }
            finally { fixture.Engine.LineWritten -= Heard; }
        }
        async Task<System.Collections.Generic.IReadOnlyList<RevisionSummary>> Revisions(string source)
            => await ServiceLocator.Revisions.ListRevisionsAsync(backup, source, destination, "default", ct);

        // ---- The earlier computer's backups (keep the latest) ----
        Assert.Equal(BackupRunStatus.Success, (await BackUp(photos)).Status);
        File.WriteAllText(Path.Combine(photos, "b.jpg"), "photo b");
        Assert.Equal(BackupRunStatus.Success, (await BackUp(photos)).Status);
        Assert.Equal(BackupRunStatus.Success, (await BackUp(oldDocs)).Status);
        var oldPhotos = Assert.Single(await Revisions(photos));
        Assert.Single(await Revisions(oldDocs));
        backup.LastSuccessUtc = DateTime.UtcNow;
        backup.SourceLastSizeBytes[photos] = 14; backup.SourceLastSizeBytes[oldDocs] = 25;
        await Task.Delay(1500, ct);

        // ---- Make this my computer: Docs is the same folder in this account ----
        var decisions = new[] { new SourceRemap.Decision(new SourceRemap.Move(backup.Id, backup.Name, oldDocs, newDocs), SourceRemap.Choice.UseFound) };
        var config = new AppConfig { Backups = { backup } };
        EarlierComputers.RecordTakeOver(config, "OLD-PC", decisions, DateTime.UtcNow);
        Assert.Equal(1, SourceRemap.Apply(config, decisions));
        ServiceLocator.Config.Update(c =>
        {
            var saved = c.Backups.Single(b => b.Id == backup.Id);
            saved.SourcePaths = backup.SourcePaths.ToList();
            saved.EarlierComputers = backup.EarlierComputers;
        });
        var entry = Assert.Single(backup.EarlierComputers);
        Assert.Equal("OLD-PC", entry.Computer);
        Assert.Equal(39, entry.Bytes);
        Assert.Equal(newDocs, Assert.Single(entry.Folders).MovedTo);
        Assert.Equal(new[] { photos, newDocs }, backup.SourcePaths);
        await Task.Delay(1500, ct);

        // ---- This computer backs up; the keep settings keep only the latest ----
        File.WriteAllText(Path.Combine(photos, "c.jpg"), "photo c");
        Assert.Equal(BackupRunStatus.Success, (await BackUp(photos)).Status);
        Assert.Equal(BackupRunStatus.Success, (await BackUp(newDocs)).Status);
        var photoRevisions = await Revisions(photos);
        Assert.Equal(2, photoRevisions.Count);
        Assert.Contains(photoRevisions, r => r.SnapshotId == oldPhotos.SnapshotId);
        Assert.Contains(lines, l => l.Contains($"Keeping snapshot {oldPhotos.SnapshotId![..8]} as well: it is OLD-PC's last backup of this folder", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("is no longer in this backup", StringComparison.Ordinal));
        var keptDocs = Assert.Single(await Revisions(oldDocs));
        Assert.Single(await Revisions(newDocs));
        ctx.Report.RecordNote("While kept", $"Keep settings: the latest only. Photos has 2 backups: this computer's and OLD-PC's last ({oldPhotos.SnapshotId![..8]}, \"{lines.First(l => l.Contains("OLD-PC's last backup", StringComparison.Ordinal)).Trim()}\"). OLD-PC's Docs, replaced by this account's Docs, keeps its backup; this account's Docs has its own.");

        // Restore files offers OLD-PC's Docs and gets the letter back from it.
        var target = ctx.MakeRestoreTarget("old-docs");
        var outcome = await ServiceLocator.Restore.RunAsync(new RestoreRequest
        {
            Backup = backup, SourcePath = oldDocs, Destination = destination, StorageName = "default",
            Revision = keptDocs.Number, SnapshotId = keptDocs.SnapshotId, Files = ["letter.txt"], IncludePatterns = ["letter.txt"], TargetPath = target,
        }, ct);
        Assert.Equal(RestoreTerminalStatus.Success, outcome.TerminalStatus);
        Assert.Equal("the old computer's letter", File.ReadAllText(Path.Combine(target, "letter.txt")));
        Assert.Equal(newDocs, EarlierComputers.OriginalPlace(backup, oldDocs, DateTime.UtcNow));
        ctx.Report.RecordNote("Restore", "letter.txt restored from OLD-PC's Docs backup, read through its own path; \"the original folder\" for it is this account's Docs.");

        // ---- After the date ----
        backup.EarlierComputers[0].KeepUntilUtc = DateTime.UtcNow.AddMinutes(-1);
        ServiceLocator.Config.Update(c => c.Backups.Single(b => b.Id == backup.Id).EarlierComputers[0].KeepUntilUtc = backup.EarlierComputers[0].KeepUntilUtc);
        lines.Clear();
        Assert.Equal(BackupRunStatus.Success, (await BackUp(photos)).Status);
        var left = Assert.Single(await Revisions(photos));
        Assert.NotEqual(oldPhotos.SnapshotId, left.SnapshotId);
        Assert.Empty(await Revisions(oldDocs));
        Assert.Contains(lines, l => l.Contains("is no longer in this backup: removing its 1 backups here.", StringComparison.Ordinal) && l.Contains("old-account", StringComparison.Ordinal));
        Assert.Equal("the old computer's letter", File.ReadAllText(Path.Combine(oldDocs, "letter.txt"))); // files on the computer are never touched
        ctx.Report.RecordNote("After the date", "The keep settings decide again: Photos keeps only this computer's latest backup, and OLD-PC's Docs backups are removed (\""
            + lines.First(l => l.Contains("no longer in this backup", StringComparison.Ordinal)).Trim() + "\"). The folders themselves are untouched.");
    }
}
