using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Backspace.Localization;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Scenarios.E2E;

/// <summary>
/// U355 part 2 and U367, with the bundled restic. A computer takes over a
/// backup with "Make this my computer": Photos is on this computer too, Docs
/// is said to be the same folder as this account's Docs, and Music is no
/// longer backed up. The old computer kept every backup; this one keeps only
/// the latest (owner, 11 December 2026: a folder said to be one here is
/// "the new folder's history (while still keeping the last backup 6 months to
/// be safe)", and erasing the backup must clean up those old folders too).
/// <list type="bullet">
/// <item>While kept: Photos keeps OLD-PC's last backup beside this computer's;
/// Docs' history is thinned with this account's Docs as one, OLD-PC's last
/// Docs backup kept; Music's backup stays and restores.</item>
/// <item>After the date: the keep settings decide for Photos and Docs alike;
/// Music's backups are removed like any folder taken out of a backup.</item>
/// <item>Erasing the backup from the destination leaves no backup of any of
/// these folders.</item>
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
        using var deadline = TestHelpers.TestTime.Deadline(TimeSpan.FromMinutes(10));
        var ct = deadline.Token;
        var photos = Path.Combine(ctx.SourcesDir, "Photos");
        var oldDocs = Path.Combine(ctx.SourcesDir, "old-account", "Docs");
        var newDocs = Path.Combine(ctx.SourcesDir, "new-account", "Docs");
        var music = Path.Combine(ctx.SourcesDir, "old-account", "Music");
        foreach (var d in new[] { photos, oldDocs, newDocs, music }) Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(photos, "a.jpg"), "photo a");
        File.WriteAllText(Path.Combine(oldDocs, "letter.txt"), "the old computer's letter");
        File.WriteAllText(Path.Combine(newDocs, "notes.txt"), "this computer's notes");
        File.WriteAllText(Path.Combine(music, "song.mp3"), "a song");

        var destination = new Destination { Name = "Disk", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("repository"),
            Encrypted = true, StoragePasswordRef = ServiceLocator.Secrets.PutNew("e77", Guid.NewGuid().ToString("N")) };
        var backup = new Backup { Name = "Pictures and papers", SourcePaths = { photos, oldDocs, music }, UseVss = false, VssDisabledAcknowledged = true,
            KeepPolicy = "", CheckSchedule = new BackupSchedule(),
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
        void Save() => ServiceLocator.Config.Update(c =>
        {
            var saved = c.Backups.Single(b => b.Id == backup.Id);
            saved.SourcePaths = backup.SourcePaths.ToList(); saved.KeepPolicy = backup.KeepPolicy;
            saved.EarlierComputers = backup.EarlierComputers;
        });

        // ---- The earlier computer: every backup kept, two of Photos and of Docs ----
        Assert.Equal(BackupRunStatus.Success, (await BackUp(photos)).Status);
        Assert.Equal(BackupRunStatus.Success, (await BackUp(oldDocs)).Status);
        await Task.Delay(1100, ct);
        File.WriteAllText(Path.Combine(photos, "b.jpg"), "photo b");
        File.WriteAllText(Path.Combine(oldDocs, "letter.txt"), "the old computer's letter, second draft");
        Assert.Equal(BackupRunStatus.Success, (await BackUp(photos)).Status);
        Assert.Equal(BackupRunStatus.Success, (await BackUp(oldDocs)).Status);
        Assert.Equal(BackupRunStatus.Success, (await BackUp(music)).Status);
        var oldPhotos = (await Revisions(photos)).OrderByDescending(r => r.CreatedUtc).ToList();
        var oldDocsBefore = (await Revisions(oldDocs)).OrderByDescending(r => r.CreatedUtc).ToList();
        Assert.Equal(2, oldPhotos.Count); Assert.Equal(2, oldDocsBefore.Count);
        backup.LastSuccessUtc = DateTime.UtcNow;
        backup.SourceLastSizeBytes[photos] = 14; backup.SourceLastSizeBytes[oldDocs] = 25;
        await Task.Delay(1500, ct);

        // ---- Make this my computer: Docs is this account's Docs, Music is no longer backed up ----
        var decisions = new[]
        {
            new SourceRemap.Decision(new SourceRemap.Move(backup.Id, backup.Name, oldDocs, newDocs), SourceRemap.Choice.UseFound),
            new SourceRemap.Decision(new SourceRemap.Move(backup.Id, backup.Name, music, null), SourceRemap.Choice.Stop),
        };
        var config = new AppConfig { Backups = { backup } };
        EarlierComputers.RecordTakeOver(config, "OLD-PC", decisions, DateTime.UtcNow);
        SourceRemap.Apply(config, decisions);
        backup.KeepPolicy = "1";
        Save();
        var entry = Assert.Single(backup.EarlierComputers);
        Assert.Equal(new[] { photos, newDocs }, backup.SourcePaths);
        await Task.Delay(1500, ct);

        // ---- This computer backs up; the keep settings keep only the latest ----
        File.WriteAllText(Path.Combine(photos, "c.jpg"), "photo c");
        Assert.Equal(BackupRunStatus.Success, (await BackUp(photos)).Status);
        Assert.Equal(BackupRunStatus.Success, (await BackUp(newDocs)).Status);
        var photoRevisions = await Revisions(photos);
        Assert.Equal(2, photoRevisions.Count);
        Assert.Contains(photoRevisions, r => r.SnapshotId == oldPhotos[0].SnapshotId);
        Assert.Contains(lines, l => l.Contains($"Keeping snapshot {oldPhotos[0].SnapshotId![..8]} as well: it is OLD-PC's last backup of this folder", StringComparison.Ordinal));
        // Docs: one history. Its oldest backup went as the keep settings say;
        // OLD-PC's last one stays the 6 months; this account's latest is kept.
        var docsHistory = await Revisions(oldDocs);
        Assert.Equal(oldDocsBefore[0].SnapshotId, Assert.Single(docsHistory).SnapshotId);
        Assert.Contains(lines, l => l.Contains($"Keeping snapshot {oldDocsBefore[0].SnapshotId![..8]} as well: it is OLD-PC's last backup of this folder", StringComparison.Ordinal));
        Assert.Single(await Revisions(newDocs));
        // Music: not here, its backup stays while kept.
        var keptMusic = Assert.Single(await Revisions(music));
        Assert.DoesNotContain(lines, l => l.Contains("is no longer in this backup", StringComparison.Ordinal));
        ctx.Report.RecordNote("While kept", $"Keep settings: the latest only. Photos: this computer's backup and OLD-PC's last ({oldPhotos[0].SnapshotId![..8]}). "
            + $"Docs, said to be this account's Docs: one history with it, OLD-PC's older Docs backup ({oldDocsBefore[1].SnapshotId![..8]}) went as the keep settings say, its last one ({oldDocsBefore[0].SnapshotId![..8]}) stays. Music, no longer backed up: its backup stays.");

        // One history (owner, 23 December 2026): this account's Docs lists
        // OLD-PC's revision too, numbered with its own, and says until when.
        var oneHistory = await ServiceLocator.Revisions.ListHistoryAsync(backup, newDocs, destination, "default", ct);
        Assert.Equal(new[] { (2, (string?)null), (1, oldDocs) }, oneHistory.Select(r => (r.Number, r.EarlierFolder)));
        Assert.Equal(oldDocsBefore[0].SnapshotId, oneHistory[1].SnapshotId);
        Assert.Equal($"OLD-PC's last revision (#1) is kept until {EarlierComputers.Date(entry.KeepUntilUtc)}. Your keep settings decide about its other revisions, and about this one after that date.",
            EarlierComputers.KeptNote(backup, newDocs, oneHistory, DateTime.UtcNow));
        Assert.Equal($"OLD-PC's revisions of this folder are kept until {EarlierComputers.Date(entry.KeepUntilUtc)}, then removed.",
            EarlierComputers.KeptNote(backup, music, [keptMusic], DateTime.UtcNow));
        // Its files are read in the folder they were backed up from.
        Assert.Equal(new[] { "letter.txt" }, (await ServiceLocator.Revisions.ListFilesAsync(backup, newDocs, destination, "default", 1, ct, oneHistory[1].SnapshotId)).Select(f => f.Path));
        Assert.Equal(new[] { "letter.txt" }, (await ServiceLocator.Revisions.ListFolderAsync(backup, newDocs, destination, "default", 1, oneHistory[1].SnapshotId, "", ct)).Select(f => f.Name));
        using (var dumped = new MemoryStream())
        {
            Assert.True(await fixture.Engine.DumpSnapshotFileAsync(backup, newDocs, destination, "default", 1, "letter.txt", dumped, ct, oneHistory[1].SnapshotId));
            Assert.Equal("the old computer's letter, second draft", System.Text.Encoding.UTF8.GetString(dumped.ToArray()));
        }
        // What the destination holds is known without reaching it, as every backup and cleanup so far left it.
        var remembered = ServiceLocator.Revisions.SavedHistoryOf(backup, newDocs, destination, "default")!;
        Assert.Equal(oneHistory.Select(r => (r.Number, r.SnapshotId)), remembered.Revisions.Select(r => (r.Number, r.SnapshotId)));

        // Restore files offers only Music beside the backup's own folders, and
        // gets files back: OLD-PC's Docs through this account's Docs.
        Assert.Equal(new[] { music }, EarlierComputers.RestorableOldFolders(backup, DateTime.UtcNow).Select(f => f.Path));
        foreach (var (folder, revision, file, text) in new[] { (newDocs, oneHistory[1], "letter.txt", "the old computer's letter, second draft"), (music, keptMusic, "song.mp3", "a song") })
        {
            var target = ctx.MakeRestoreTarget(Path.GetFileName(folder) + "-back");
            var outcome = await ServiceLocator.Restore.RunAsync(new RestoreRequest
            {
                Backup = backup, SourcePath = folder, Destination = destination, StorageName = "default",
                Revision = revision.Number, SnapshotId = revision.SnapshotId, Files = [file], IncludePatterns = [file], TargetPath = target,
            }, ct);
            Assert.Equal(RestoreTerminalStatus.Success, outcome.TerminalStatus);
            Assert.Equal(text, File.ReadAllText(Path.Combine(target, file)));
        }
        Assert.Equal(newDocs, EarlierComputers.OriginalPlace(backup, oldDocs, DateTime.UtcNow));
        Assert.Equal(music, EarlierComputers.OriginalPlace(backup, music, DateTime.UtcNow));
        ctx.Report.RecordNote("Restore", "This account's Docs lists its own revision (#2) and OLD-PC's (#1) as one; letter.txt restored from #1, and song.mp3 from Music, no longer backed up and listed apart.");

        // ---- After the date ----
        backup.EarlierComputers[0].KeepUntilUtc = DateTime.UtcNow.AddMinutes(-1);
        Save();
        // Past the date: nothing is listed apart any more, and nothing is said to be kept.
        Assert.Empty(EarlierComputers.RestorableOldFolders(backup, DateTime.UtcNow));
        Assert.Null(EarlierComputers.KeptNote(backup, newDocs, oneHistory, DateTime.UtcNow));
        lines.Clear();
        File.WriteAllText(Path.Combine(newDocs, "notes.txt"), "this computer's notes, later");
        Assert.Equal(BackupRunStatus.Success, (await BackUp(photos)).Status);
        Assert.Equal(BackupRunStatus.Success, (await BackUp(newDocs)).Status);
        Assert.NotEqual(oldPhotos[0].SnapshotId, Assert.Single(await Revisions(photos)).SnapshotId);
        Assert.Empty(await Revisions(oldDocs));
        // The saved list follows the cleanup, before the destination is read
        // again: the keep settings removed OLD-PC's last Docs revision.
        var newest = Assert.Single(ServiceLocator.Revisions.SavedHistoryOf(backup, newDocs, destination, "default")!.Revisions);
        Assert.Equal(newest.SnapshotId, Assert.Single(await ServiceLocator.Revisions.ListHistoryAsync(backup, newDocs, destination, "default", ct)).SnapshotId);
        ctx.Report.RecordNote("Restore files after the date", "This account's Docs lists its own latest revision only: the keep settings removed OLD-PC's.");
        // Destination out of reach (here its folder is moved away): what it
        // held is still shown, with the reason in plain words.
        var repository = destination.PathOrSubpath;
        var unplugged = repository + "-unplugged";
        Directory.Move(repository, unplugged);
        try
        {
            Assert.Equal(newest.SnapshotId, Assert.Single(ServiceLocator.Revisions.SavedHistoryOf(backup, newDocs, destination, "default")!.Revisions).SnapshotId);
            var unreadable = await Assert.ThrowsAnyAsync<Exception>(() => ServiceLocator.Revisions.ListHistoryAsync(backup, newDocs, destination, "default", ct));
            var trouble = DestinationTrouble.Of(destination, unreadable, text => text);
            Assert.True(trouble.Away);
            Assert.Equal($"The folder {repository} can't be found.", trouble.Reason);
            ctx.Report.RecordNote("Destination out of reach", "With the destination moved away, its last known revision is still listed, under: " + trouble.WithSavedList(DateTime.UtcNow));
        }
        finally { Directory.Move(unplugged, repository); }
        Assert.Single(await Revisions(newDocs));
        Assert.Empty(await Revisions(music));
        Assert.Contains(lines, l => l.Contains("is no longer in this backup: removing its 1 backups here.", StringComparison.Ordinal) && l.Contains("Music", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("is no longer in this backup", StringComparison.Ordinal) && l.Contains("Docs", StringComparison.Ordinal));
        Assert.Equal("the old computer's letter, second draft", File.ReadAllText(Path.Combine(oldDocs, "letter.txt"))); // files on the computer are never touched
        ctx.Report.RecordNote("After the date", "The keep settings decide alone: Photos and Docs keep only this computer's latest backup (OLD-PC's last Docs backup went as part of Docs' history, not as a folder taken out), and Music's backups are removed (\""
            + lines.First(l => l.Contains("no longer in this backup", StringComparison.Ordinal)).Trim() + "\"). The folders themselves are untouched.");

        // ---- Erasing the backup leaves nothing of any folder ----
        // A folder taken out before any cleanup ran, and named nowhere in the
        // settings any more, must go with the backup too.
        var extra = Path.Combine(ctx.SourcesDir, "Extra");
        Directory.CreateDirectory(extra); File.WriteAllText(Path.Combine(extra, "x.txt"), "extra");
        backup.SourcePaths.Add(extra); Save();
        Assert.Equal(BackupRunStatus.Success, (await BackUp(extra)).Status);
        backup.SourcePaths.Remove(extra); Save();
        Assert.Single(await Revisions(extra));
        var report = await ServiceLocator.Cleaner.EraseBackupFromDestinationAsync(ServiceLocator.Config.Current.Backups.Single(b => b.Id == backup.Id), destination, "default", ct);
        foreach (var folder in new[] { photos, newDocs, oldDocs, music, extra })
            Assert.Empty(await Revisions(folder));
        Assert.Equal(3, report.DeletedSnapshotIds.Count);
        ctx.Report.RecordNote("Erase", $"Erasing the backup from «Disk» removed its {report.DeletedSnapshotIds.Count} backups: Photos', Docs' and those of Extra, a folder taken out before any cleanup ran and named nowhere in the settings. None is left.");
    }
}
