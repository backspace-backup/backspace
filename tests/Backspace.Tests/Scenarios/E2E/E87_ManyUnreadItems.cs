using System;
using System.Collections.Generic;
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
/// U421 (owner, 19 December 2026, a second computer): a backup that could not
/// read 3,972 items (Windows' container images) made a snapshot naming every
/// one of them (patch 0010). restic ls prints the snapshot on its first line,
/// so that line held about 600,000 characters, and every listing of the
/// snapshot stopped at it: the restore check failed with "The restore process
/// returned an unexpectedly large output line", and Restore files could not
/// show the revision's files either. With the real restic: a backup while
/// another program holds 1,200 long-named files open without sharing them
/// ends with a warning; its revision's files are listed, and its restore
/// check passes.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class E87_ManyUnreadItems(ITestOutputHelper output) : BackupE2EBase(output)
{
    protected override string ScenarioName => "E87-many-unread-items";
    [AvaloniaFact] public Task Run_E87() => Run();

    private const int Held = 1200;

    protected override async Task RunE2EAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        // As in E84: only Windows lets a program keep others from reading a
        // file without changing its permissions.
        if (!OperatingSystem.IsWindows()) ctx.Skip("Windows only: files held open without sharing");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var ct = deadline.Token;
        var source = Path.Combine(ctx.SourcesDir, "documents");
        var busy = Path.Combine(source, "held-open-by-another-program");
        Directory.CreateDirectory(busy);
        for (var i = 0; i < 20; i++) File.WriteAllText(Path.Combine(source, $"letter-{i:00}.txt"), $"letter {i}");
        var held = new List<string>();
        for (var i = 0; i < Held; i++)
        {
            var path = Path.Combine(busy, $"a-file-with-a-long-name-like-those-in-windows-container-images-{i:0000}-{new string('x', 40)}.dat");
            File.WriteAllText(path, "held");
            held.Add(path);
        }
        var dest = new Destination { Name = "Google Drive - backups", Kind = DestinationKind.LocalFolder,
            PathOrSubpath = ctx.MakeLocalDestination("repo"), Encrypted = true,
            StoragePasswordRef = ServiceLocator.Secrets.PutNew("e87", Guid.NewGuid().ToString("N")) };
        // a second computer's check: 1% of the files, at most 1 GiB.
        var check = new BackupCheck { Kind = CheckKind.TestRestore, SamplePercent = 1, MaximumBytes = BackupCheck.OneGiB,
            Schedule = new() { Frequency = ScheduleFrequency.Monthly } };
        var backup = new Backup { Name = "Documents", SourcePaths = { source }, UseVss = false, VssDisabledAcknowledged = true,
            AbortOnMeteredNetwork = false, PruneSchedule = new BackupSchedule(), Checks = { check },
            Targets = { new BackupTarget { DestinationId = dest.Id, StorageName = "default" } } };
        ServiceLocator.Config.Update(c => { c.Destinations.Add(dest); c.Backups.Add(backup); });

        var streams = held.Select(p => new FileStream(p, FileMode.Open, FileAccess.ReadWrite, FileShare.None)).ToList();
        // Through the orchestrator, as the schedule runs it: recorded in the
        // backup's history, so its check may run.
        try { Assert.Equal(BackupRunStatus.Warning, (await ServiceLocator.Orchestrator.RunBackupAsync(ServiceLocator.Config.Current.Backups.Single(), ct)).Status); }
        finally { foreach (var s in streams) s.Dispose(); }

        var revision = Assert.Single(await fixture.Engine.ListSnapshotsAsync(backup, source, dest, "default", ct));
        Assert.Equal(Held, revision.NotRead);
        // Since 0.19.1-backspace.20 the snapshot's record keeps only the count
        // (U421, owner, 19 December 2026): the list is a file at the top of the
        // revision, read when the revision is picked.
        Assert.Empty(revision.NotReadItems);
        var reads = 0;
        void Counted(string _) => Interlocked.Increment(ref reads);
        fixture.Engine.NotReadListRead += Counted;
        IReadOnlyList<string> items;
        try
        {
            items = await revision.NotReadItemsAsync(ct);
            Assert.Same(items, await revision.NotReadItemsAsync(ct));
        }
        finally { fixture.Engine.NotReadListRead -= Counted; }
        Assert.Equal(1, reads);
        Assert.Equal(Held, items.Count);
        Assert.Equal(Held, revision.NotReadItems.Count);
        Assert.All(items, item => Assert.StartsWith("/held-open-by-another-program/a-file-with-a-long-name", item));
        // Named in the record, as before, they made restic ls's first line
        // longer than the 128 KiB a line could hold.
        var named = items.Sum(item => (source + item).Replace("\\", "\\\\").Length + 3);
        Assert.True(named > StreamingRestoreProcess.MaximumLineCharacters, $"the list names {named:N0} characters of paths");

        // The restore check, as the schedule runs it after a backup.
        var saved = ServiceLocator.Config.Current.Backups.Single();
        var run = await ServiceLocator.Orchestrator.RunCheckAsync(saved, saved.Checks.Single(), ct);
        Assert.True(run.LogPath.Length > 0, $"{run.Status}: {run.Summary} / {string.Join(" | ", run.Cells.Select(c => c.Status + " " + c.Summary))}");
        var log = File.ReadAllText(run.LogPath);
        Assert.DoesNotContain("unexpectedly large output line", log);
        Assert.True(run.Status == BackupRunStatus.Success, $"{run.Status}: {run.Summary}\n{log}");

        // Restore files: the revision's files are listed.
        var files = await ServiceLocator.Revisions.ListFilesAsync(backup, source, dest, "default", revision.Number, ct, revision.SnapshotId);
        Assert.Equal(20, files.Count);
        Assert.DoesNotContain(files, f => f.Path.Contains("held-open", StringComparison.Ordinal));

        ctx.Report.RecordNote("Many items not read", $"A backup while another program held {Held:N0} long-named files open ended with a warning; its revision's record keeps only the count, "
            + $"and its file at the top names all {Held:N0} (about {named:N0} characters, which in the record made the first line restic ls prints longer than the {StreamingRestoreProcess.MaximumLineCharacters:N0} a line could hold). "
            + $"Restore files lists its {files.Count} files, and its restore check (1% of files, at most 1 GiB) ends {run.Status}: \"{run.Summary}\".");
    }
}
