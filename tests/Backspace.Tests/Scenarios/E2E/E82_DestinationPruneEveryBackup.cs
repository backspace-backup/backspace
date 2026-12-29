using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Scenarios.E2E;

/// <summary>
/// U395 (owner, 14 December 2026): "Wouldn't it make sense to have the prune
/// button in Destinations? ... This pruning would apply to all backups using
/// this destination. Helpful when you need to quickly save space on cloud
/// storage for example." Clicks Prune on a destination row with the real
/// restic: every backup stored there keeps only its latest revision; the same
/// backups on another destination, and a backup stored only elsewhere, keep all.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class E82_DestinationPruneEveryBackup : BackupE2EBase
{
    public E82_DestinationPruneEveryBackup(ITestOutputHelper output) : base(output) { }
    protected override string ScenarioName => "E82-destination-prune-every-backup";
    [AvaloniaFact] public async Task Run_E82() => await Run();

    protected override async Task RunE2EAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        using var deadline = TestHelpers.TestTime.Deadline(TimeSpan.FromMinutes(6));
        var ct = deadline.Token;
        Destination Disk(string name, string folder) => new()
        {
            Name = name, Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination(folder), Encrypted = true,
            StoragePasswordRef = ServiceLocator.Secrets.PutNew("e82-" + folder, Guid.NewGuid().ToString("N")),
        };
        var drive = Disk("Google Drive - backups", "drive");
        var passport = Disk("My Passport", "passport");
        Backup Make(string name, params Destination[] on)
        {
            var source = Path.Combine(ctx.SourcesDir, name);
            Directory.CreateDirectory(source);
            var backup = new Backup { Name = name, SourcePaths = { source }, UseVss = false, VssDisabledAcknowledged = true,
                PruneSchedule = new BackupSchedule(), CheckSchedule = new BackupSchedule() };
            foreach (var d in on) backup.Targets.Add(new BackupTarget { DestinationId = d.Id, StorageName = "default" });
            return backup;
        }
        var localC = Make("local_c", drive, passport);
        var localD = Make("local_d", drive);
        var localE = Make("local_e", passport);
        ServiceLocator.Config.Update(c => { c.Destinations.Add(drive); c.Destinations.Add(passport); c.Backups.AddRange(new[] { localC, localD, localE }); });

        // Three revisions of each backup on each of its destinations.
        for (var version = 1; version <= 3; version++)
            foreach (var backup in new[] { localC, localD, localE })
            {
                File.WriteAllText(Path.Combine(backup.SourcePaths[0], "notes.txt"), backup.Name + " version " + version);
                foreach (var target in backup.Targets)
                {
                    var dest = target.DestinationId == drive.Id ? drive : passport;
                    Assert.Equal(BackupRunStatus.Success, (await fixture.Engine.BackupPruneCheckAsync(backup, backup.SourcePaths[0], dest, "default", ct)).Status);
                }
            }
        async Task<int> Revisions(Backup backup, Destination dest)
            => (await fixture.Engine.ListSnapshotsAsync(backup, backup.SourcePaths[0], dest, "default", ct)).Count;
        Assert.Equal(3, await Revisions(localC, drive));
        Assert.Equal(3, await Revisions(localD, drive));

        var vm = new DestinationsViewModel();
        var window = ctx.Driver.Show(new Window { Width = 1000, Height = 360, Content = new DestinationsView { DataContext = vm } });
        DestinationsViewModel.OwnerForTests = () => window;
        try
        {
            ctx.Driver.Pump();
            ctx.Snapshot(window, "1-destinations-with-prune", "Destinations page: each destination row has Edit, Prune (amber, scissors) and Delete. Google Drive - backups holds local_c and local_d, My Passport holds local_c and local_e, each with 3 revisions.");

            // The first row is Google Drive - backups.
            Assert.True(ctx.Driver.ClickButton(window, "Prune"));
            ctx.Driver.Pump();
            var dialog = window.OwnedWindows.OfType<DestructiveConfirmWindow>().Single();
            var text = dialog.FindControl<TextBlock>("SubtitleBlock")!.Text!;
            Assert.Contains("every backup on «Google Drive - backups»", text);
            Assert.Contains("«local_c», «local_d»", text);
            Assert.DoesNotContain("local_e", text);
            ctx.Snapshot(dialog, "2-confirm", "Prune on Google Drive - backups: «Keep only the latest revision?» names local_c and local_d (not local_e, stored only on My Passport); type OK to confirm.");
            Assert.True(ctx.Driver.EnterText(dialog, "ConfirmInput", "OK"));
            ctx.Driver.ClickByName(dialog, "ProceedButton");

            var progressSeen = false;
            while (vm.PruneCommand.IsRunning)
            {
                ct.ThrowIfCancellationRequested();
                if (!progressSeen && window.OwnedWindows.OfType<ErasingProgressWindow>().FirstOrDefault() is { } progress)
                {
                    progressSeen = true;
                    ctx.Snapshot(progress, "3-pruning", "While it runs: «Pruning Google Drive - backups» with the backup being pruned and restic's progress.");
                }
                if (window.OwnedWindows.OfType<DestructiveConfirmWindow>().FirstOrDefault() is { } failure)
                    Assert.Fail("Prune reported a failure: " + failure.FindControl<TextBlock>("SubtitleBlock")!.Text);
                await ctx.Driver.PumpAsync(200);
            }

            // Delete while a snapshot of any destination is mounted: refused,
            // and the destination stays with its backups (U463).
            using (await SnapshotReaders.HoldAsync(passport, "default", SnapshotReaders.Kind.Mount, null, ct))
            {
                Assert.True(ctx.Driver.ClickButton(window, "Delete"));
                ctx.Driver.Pump();
                var confirm = window.OwnedWindows.OfType<DestructiveConfirmWindow>().Single();
                Assert.True(ctx.Driver.EnterText(confirm, "ConfirmInput", "OK"));
                ctx.Driver.ClickByName(confirm, "ProceedButton");
                DestructiveConfirmWindow? said = null;
                while ((said = window.OwnedWindows.OfType<DestructiveConfirmWindow>().FirstOrDefault(w => w != confirm)) is null)
                {
                    ct.ThrowIfCancellationRequested();
                    await ctx.Driver.PumpAsync(100);
                }
                ctx.Snapshot(said, "4-delete-refused", "Delete while a snapshot is mounted: «Google Drive - backups» was not removed, and why. Nothing was changed.");
                Assert.Contains("was not removed", said.FindControl<TextBlock>("TitleBlock")!.Text);
                Assert.Contains("mounted as a drive", said.FindControl<TextBlock>("SubtitleBlock")!.Text);
                said.Close();
                while (vm.DeleteCommand.IsRunning) await ctx.Driver.PumpAsync(50);
            }
            Assert.Contains(ServiceLocator.Config.Current.Destinations, d => d.Id == drive.Id);
            Assert.Contains(ServiceLocator.Config.Current.Backups.Single(b => b.Id == localC.Id).Targets, t => t.DestinationId == drive.Id);
        }
        finally { DestinationsViewModel.OwnerForTests = null; window.Close(); }

        var after = new Dictionary<string, int>
        {
            ["local_c on Google Drive"] = await Revisions(localC, drive),
            ["local_d on Google Drive"] = await Revisions(localD, drive),
            ["local_c on My Passport"] = await Revisions(localC, passport),
            ["local_e on My Passport"] = await Revisions(localE, passport),
        };
        Assert.Equal(1, after["local_c on Google Drive"]);
        Assert.Equal(1, after["local_d on Google Drive"]);
        Assert.Equal(3, after["local_c on My Passport"]);   // the same backup elsewhere keeps all
        Assert.Equal(3, after["local_e on My Passport"]);   // a backup only elsewhere keeps all
        // The one kept is the latest.
        var restored = ctx.MakeRestoreTarget("latest");
        var latest = (await fixture.Engine.ListSnapshotsAsync(localD, localD.SourcePaths[0], drive, "default", ct)).Single();
        await fixture.Engine.RestoreFilesAsync(localD, localD.SourcePaths[0], drive, "default", latest.Number, new[] { "notes.txt" }, restored, null, ct,
            expectedSnapshotId: latest.SnapshotId);
        Assert.Equal("local_d version 3", File.ReadAllText(Directory.EnumerateFiles(restored, "notes.txt", SearchOption.AllDirectories).Single()));
        ctx.Report.RecordNote("Revisions after Prune on Google Drive - backups", string.Join("; ", after.Select(p => $"{p.Key}: {p.Value}")) +
            " (3 each before). The revision kept is the latest: local_d's notes.txt restores as «local_d version 3».");
    }
}
