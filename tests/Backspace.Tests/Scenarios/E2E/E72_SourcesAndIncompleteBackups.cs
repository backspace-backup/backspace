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
/// U292 (owner, 2 December 2026, "all go"), with the bundled restic:
/// <list type="bullet">
/// <item>A folder re-added with another spelling of its path (Windows) keeps
/// its history: Restore lists the earlier snapshots with it.</item>
/// <item>A folder removed from the backup: "at the next backup run it should
/// detect a source is orphan and just clean up everything (no revision of this
/// source should remain)". A folder still in the backup keeps its history.</item>
/// <item>With "keep the latest", a backup that could not read every file no
/// longer removes the last complete one; the next complete backup does.</item>
/// </list>
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class E72_SourcesAndIncompleteBackups : BackupE2EBase
{
    public E72_SourcesAndIncompleteBackups(ITestOutputHelper output) : base(output) { }
    protected override string ScenarioName => "E72-sources-and-incomplete-backups";
    [AvaloniaFact] public async Task Run_E72() => await Run();

    protected override async Task RunE2EAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        using var deadline = TestHelpers.TestTime.Deadline(TimeSpan.FromMinutes(10));
        var ct = deadline.Token;
        var photos = Path.Combine(ctx.SourcesDir, "Photos");
        var docs = Path.Combine(ctx.SourcesDir, "Docs");
        Directory.CreateDirectory(photos); Directory.CreateDirectory(docs);
        File.WriteAllText(Path.Combine(photos, "a.jpg"), "photo a");
        File.WriteAllText(Path.Combine(docs, "letter.txt"), "letter");

        var destination = new Destination { Name = "Disk", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("repository"),
            Encrypted = true, StoragePasswordRef = ServiceLocator.Secrets.PutNew("e72", Guid.NewGuid().ToString("N")) };
        var backup = new Backup { Name = "Pictures and papers", SourcePaths = { photos, docs }, UseVss = false, VssDisabledAcknowledged = true,
            KeepPolicy = "", CheckSchedule = new BackupSchedule(),
            Targets = { new BackupTarget { DestinationId = destination.Id, StorageName = "default" } } };
        ServiceLocator.Config.Update(c => { c.Destinations.Add(destination); c.Backups.Add(backup); });
        async Task<RunRecord> BackUp(string source) => await fixture.Engine.BackupPruneCheckAsync(backup, source, destination, "default", ct);
        async Task<int> Revisions(string source) => (await ServiceLocator.Revisions.ListRevisionsAsync(backup, source, destination, "default", ct)).Count;

        Assert.Equal(BackupRunStatus.Success, (await BackUp(photos)).Status);
        Assert.Equal(BackupRunStatus.Success, (await BackUp(docs)).Status);

        // ---- 1. Photos re-added as "photos" ----
        var respelled = Path.Combine(ctx.SourcesDir, "photos");
        if (!Directory.Exists(respelled))
        {
            // Linux: names differing only in case are two folders, so there is
            // no other spelling of the same one (U331). Photos backed up again.
            respelled = photos;
            File.WriteAllText(Path.Combine(photos, "b.jpg"), "photo b");
            Assert.Equal(BackupRunStatus.Success, (await BackUp(photos)).Status);
            Assert.Equal(2, await Revisions(photos));
            ctx.Report.RecordNote("Respelled folder", "Not applicable here: this file system tells names apart by case, so \"photos\" is another folder.");
        }
        else
        {
            backup.SourcePaths[0] = respelled;
            ServiceLocator.Config.Update(c => c.Backups.Single(b => b.Id == backup.Id).SourcePaths[0] = respelled);
            Assert.NotEqual(ResticEngine.MakePlanId(backup, photos, destination, "default"), ResticEngine.MakePlanId(backup, respelled, destination, "default"));
            File.WriteAllText(Path.Combine(photos, "b.jpg"), "photo b");
            var afterRespelling = await BackUp(respelled);
            Assert.Equal(BackupRunStatus.Success, afterRespelling.Status);
            // Kept with it (every snapshot kept here): its earlier one and the new one.
            Assert.Equal(2, await Revisions(respelled));
            Assert.Equal(0, await Revisions(photos)); // the old spelling's label holds nothing any more
            Assert.Equal(1, await Revisions(docs));
            ctx.Report.RecordNote("Respelled folder", $"Photos re-added as photos: its earlier backup was relabelled to the new spelling, so Restore lists both backups with it. Docs untouched: {await Revisions(docs)} backup.");
        }

        // ---- 2. Docs removed from the backup ----
        // A user folder named Docs beside the repository, and Docs itself on
        // the computer: neither is a backup, neither may be touched (owner,
        // 2 December 2026: "absolutely no risk of Backspace deleting a folder
        // that may have the same name").
        var lookalike = Path.Combine(Path.GetDirectoryName(destination.PathOrSubpath)!, "Docs");
        Directory.CreateDirectory(lookalike);
        File.WriteAllText(Path.Combine(lookalike, "mine.txt"), "not a backup");
        backup.SourcePaths.Remove(docs);
        ServiceLocator.Config.Update(c => c.Backups.Single(b => b.Id == backup.Id).SourcePaths.Remove(docs));
        var lines = new System.Collections.Generic.List<string>();
        void Heard(string line) { lock (lines) lines.Add(line); }
        fixture.Engine.LineWritten += Heard;
        try { Assert.Equal(BackupRunStatus.Success, (await BackUp(respelled)).Status); }
        finally { fixture.Engine.LineWritten -= Heard; }
        Assert.Contains(lines, l => l.Contains("is no longer in this backup: removing its 1 backups here.", StringComparison.Ordinal) && l.Contains("Docs", StringComparison.Ordinal));
        Assert.Equal("letter", File.ReadAllText(Path.Combine(docs, "letter.txt")));
        Assert.Equal("not a backup", File.ReadAllText(Path.Combine(lookalike, "mine.txt")));
        Assert.True(Directory.Exists(destination.PathOrSubpath));
        // Its space is freed in the same run, not up to a week later (U463).
        Assert.Contains(lines, l => l.Contains("Removing stored data no backup uses any more", StringComparison.Ordinal));
        Assert.False(MaintenanceRecords.SpaceToFree(ResticEngine.MakeRepoId(destination, "default"), ct));
        // Docs' history is gone; Photos keeps its latest.
        Assert.Equal(0, await Revisions(docs));
        Assert.Equal(3, await Revisions(respelled));
        ctx.Report.RecordNote("Removed folder", "Docs removed from the backup: the next backup said \"" + lines.First(l => l.Contains("no longer in this backup", StringComparison.Ordinal)) + "\", and Docs has no backup left there; the Docs folder on the computer and a user folder named Docs beside the repository are untouched. photos keeps its 3 backups.");
        backup.KeepPolicy = "1";
        ServiceLocator.Config.Update(c => c.Backups.Single(b => b.Id == backup.Id).KeepPolicy = "1");
        Assert.Equal(BackupRunStatus.Success, (await BackUp(respelled)).Status);
        Assert.Equal(1, await Revisions(respelled));

        // The computer's clock ahead by a year (as if the last backup were a
        // year old): the cleanup right after removed every older backup. It
        // waits, and says so (U463).
        var plan = ResticEngine.MakePlanId(backup, respelled, destination, "default");
        var latest = MaintenanceRecords.RememberedSnapshot(plan, ct);
        MaintenanceRecords.BackupFinished(plan, DateTime.UtcNow.AddDays(-400), latest, ct);
        lines.Clear();
        fixture.Engine.LineWritten += Heard;
        try { Assert.Equal(BackupRunStatus.Success, (await BackUp(respelled)).Status); }
        finally { fixture.Engine.LineWritten -= Heard; }
        Assert.Equal(2, await Revisions(respelled)); // keep the latest only, and yet both are there
        Assert.Contains(lines, l => l.Contains("No older backup is removed yet: this one came 400 days after the one before it.", StringComparison.Ordinal));
        ctx.Report.RecordNote("Clock ahead by a year", "\"" + lines.First(l => l.Contains("No older backup is removed yet", StringComparison.Ordinal)).Trim() + "\" Both backups are still there.");
        // Three days on, it is a cleanup like any other.
        Assert.NotNull(MaintenanceRecords.AwayBefore(plan, DateTime.UtcNow.AddDays(2), TimeSpan.FromDays(1), ct));
        Assert.Null(MaintenanceRecords.AwayBefore(plan, DateTime.UtcNow.AddDays(4), TimeSpan.FromDays(1), ct));
        Assert.Null(MaintenanceRecords.AwayBefore(plan, DateTime.UtcNow, TimeSpan.FromDays(366), ct)); // once a year: not away
        MaintenanceRecords.BackupFinished(plan, DateTime.UtcNow.AddDays(-500), latest, ct);
        MaintenanceRecords.GapForgotten(plan, ct);
        Assert.Equal(BackupRunStatus.Success, (await BackUp(respelled)).Status);
        Assert.Equal(1, await Revisions(respelled));

        // Removed with a policy that also removes older ones: the run counts
        // both (U463: only the policy's were counted).
        backup.SourcePaths.Add(docs);
        Assert.Equal(BackupRunStatus.Success, (await BackUp(docs)).Status);
        Assert.Equal(1, await Revisions(docs));
        backup.SourcePaths.Remove(docs);
        Assert.Equal(2, (await BackUp(respelled)).SnapshotsRemoved);
        Assert.Equal((1, 0), (await Revisions(respelled), await Revisions(docs)));

        // ---- 3. A backup that cannot read a file keeps the last complete one ----
        if (!OperatingSystem.IsWindows())
        {
            // An open file can't be kept from restic here (locks are advisory),
            // and the tests never change permissions.
            ctx.Report.RecordNote("Backup with warnings", "Windows only: on macOS and Linux an open file can still be read.");
            return;
        }
        var locked = Path.Combine(photos, "locked.jpg");
        File.WriteAllText(locked, "in use");
        RunRecord incomplete;
        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            incomplete = await BackUp(respelled);
        Assert.Equal(BackupRunStatus.Warning, incomplete.Status);
        Assert.Equal(2, await Revisions(respelled)); // the complete one is kept with it
        var complete = await BackUp(respelled);
        Assert.Equal(BackupRunStatus.Success, complete.Status);
        Assert.Equal(1, await Revisions(respelled)); // complete again: the rule applies as before
        ctx.Report.RecordNote("Backup with warnings", "With keep the latest, a backup that could not read locked.jpg kept the previous complete backup too (2 left); the next complete backup applied the rule again (1 left).");
    }
}
