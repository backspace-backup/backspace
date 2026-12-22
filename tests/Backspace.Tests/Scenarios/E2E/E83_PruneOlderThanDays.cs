using System;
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
/// U395 (owner, 14 December 2026): "Could we add a way to also choose another
/// age rather than all revisions except latest? So we can easily erase let's
/// say the revisions older than 30 days without having to change the normal
/// retention rules. ... To be offered both in the Destinations prune and in
/// backup/destination prune." With the real restic: Prune in Destinations,
/// then in the backup's settings, each choosing "the revisions of the last
/// 30 days". Revisions older than that go, newer ones stay, the latest always
/// stays, and the backup's own retention rule is unchanged.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class E83_PruneOlderThanDays : BackupE2EBase
{
    public E83_PruneOlderThanDays(ITestOutputHelper output) : base(output) { }
    protected override string ScenarioName => "E83-prune-older-than-days";
    [AvaloniaFact] public async Task Run_E83() => await Run();

    protected override async Task RunE2EAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        using var deadline = TestHelpers.TestTime.Deadline(TimeSpan.FromMinutes(6));
        var ct = deadline.Token;
        var drive = new Destination
        {
            Name = "Google Drive - backups", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("drive"), Encrypted = true,
            StoragePasswordRef = ServiceLocator.Secrets.PutNew("e83-drive", Guid.NewGuid().ToString("N")),
        };
        var source = Path.Combine(ctx.SourcesDir, "local_c");
        Directory.CreateDirectory(source);
        var backup = new Backup { Name = "local_c", SourcePaths = { source }, UseVss = false, VssDisabledAcknowledged = true,
            KeepPolicy = "10", PruneSchedule = new BackupSchedule(), CheckSchedule = new BackupSchedule(),
            Targets = { new BackupTarget { DestinationId = drive.Id, StorageName = "default" } } };
        ServiceLocator.Config.Update(c => { c.Destinations.Add(drive); c.Backups.Add(backup); });

        // Five revisions, a little more than a second apart.
        for (var version = 1; version <= 5; version++)
        {
            File.WriteAllText(Path.Combine(source, "notes.txt"), "version " + version);
            Assert.Equal(BackupRunStatus.Success, (await fixture.Engine.BackupPruneCheckAsync(backup, source, drive, "default", ct)).Status);
            await Task.Delay(1200, ct);
        }
        async Task<System.Collections.Generic.List<RevisionSummary>> Revisions()
            => (await fixture.Engine.ListSnapshotsAsync(backup, source, drive, "default", ct)).OrderBy(r => r.CreatedUtc).ToList();
        var before = await Revisions();
        Assert.Equal(5, before.Count);
        // "Now" is set so that 30 days ago falls just before revision 2: revision 1 is older than 30 days.
        var clock = BackupEditorViewModel.PruneClock;
        BackupEditorViewModel.PruneClock = () => before[1].CreatedUtc.AddDays(30).AddMilliseconds(-500);

        var vm = new DestinationsViewModel();
        var window = ctx.Driver.Show(new Window { Width = 1000, Height = 360, Content = new DestinationsView { DataContext = vm } });
        DestinationsViewModel.OwnerForTests = () => window;
        BackupEditorViewModel.OwnerForTests = () => window;
        try
        {
            ctx.Driver.Pump();
            Assert.True(ctx.Driver.ClickButton(window, "Prune"));
            ctx.Driver.Pump();
            var dialog = window.OwnedWindows.OfType<DestructiveConfirmWindow>().Single();
            // As before until the age is chosen.
            Assert.Equal("Keep only the latest revision?", dialog.FindControl<TextBlock>("TitleBlock")!.Text);
            ctx.Snapshot(dialog, "1-choice-latest", "Prune on Google Drive - backups: a «Keep» choice, «Only the latest revision» selected by default, the title and text as before.");
            dialog.FindControl<RadioButton>("KeepDaysOption")!.IsChecked = true; // as a click does
            ctx.Driver.Pump();
            Assert.Equal("Remove revisions older than 30 days?", dialog.FindControl<TextBlock>("TitleBlock")!.Text);
            var text = dialog.FindControl<TextBlock>("SubtitleBlock")!.Text!;
            Assert.Contains("every backup on «Google Drive - backups» older than 30 days", text);
            Assert.Contains("The most recent one of each is kept, however old", text);
            Assert.Equal(30, dialog.KeepDays);
            ctx.Snapshot(dialog, "2-choice-30-days", "«The revisions of the last 30 days, and the latest one» chosen: the title becomes «Remove revisions older than 30 days?» and the text says the latest of each backup is kept however old.");
            Assert.True(ctx.Driver.EnterText(dialog, "ConfirmInput", "OK"));
            ctx.Driver.ClickByName(dialog, "ProceedButton");
            while (vm.PruneCommand.IsRunning)
            {
                ct.ThrowIfCancellationRequested();
                if (window.OwnedWindows.OfType<DestructiveConfirmWindow>().FirstOrDefault() is { } failure)
                    Assert.Fail("Prune reported a failure: " + failure.FindControl<TextBlock>("SubtitleBlock")!.Text);
                await ctx.Driver.PumpAsync(200);
            }
            var afterDestinations = await Revisions();
            Assert.Equal(before.Skip(1).Select(r => r.CreatedUtc), afterDestinations.Select(r => r.CreatedUtc));

            // The backup's settings: Prune on its destination, 30 days with "now"
            // 30 days after revision 4, so revisions 2 and 3 go.
            BackupEditorViewModel.PruneClock = () => before[3].CreatedUtc.AddDays(30).AddMilliseconds(-500);
            using var editor = new BackupEditorViewModel(ServiceLocator.Config.Current.Backups.Single(), false);
            var row = editor.Targets.Single();
            var pruning = editor.PruneToLatestCommand.ExecuteAsync(row);
            for (var i = 0; i < 100 && !window.OwnedWindows.OfType<DestructiveConfirmWindow>().Any(); i++) await ctx.Driver.PumpAsync(20);
            var fromEditor = window.OwnedWindows.OfType<DestructiveConfirmWindow>().Single();
            fromEditor.FindControl<RadioButton>("KeepDaysOption")!.IsChecked = true;
            ctx.Driver.Pump();
            Assert.Contains("The revisions of «local_c» on «Google Drive - backups» older than 30 days", fromEditor.FindControl<TextBlock>("SubtitleBlock")!.Text);
            ctx.Snapshot(fromEditor, "3-editor-30-days", "The backup's own Prune (its Destinations tab) offers the same choice: «The revisions of local_c on Google Drive - backups older than 30 days will be deleted».");
            Assert.True(ctx.Driver.EnterText(fromEditor, "ConfirmInput", "OK"));
            ctx.Driver.ClickByName(fromEditor, "ProceedButton");
            while (!pruning.IsCompleted) { ct.ThrowIfCancellationRequested(); await ctx.Driver.PumpAsync(200); }
            await pruning;
        }
        finally
        {
            BackupEditorViewModel.PruneClock = clock;
            DestinationsViewModel.OwnerForTests = null;
            BackupEditorViewModel.OwnerForTests = null;
            window.Close();
        }

        var after = await Revisions();
        Assert.Equal(new[] { before[3].CreatedUtc, before[4].CreatedUtc }, after.Select(r => r.CreatedUtc));
        // The backup's own rule is unchanged: a one-off cleanup.
        Assert.Equal("10", ServiceLocator.Config.Current.Backups.Single().KeepPolicy);
        // The latest is still the latest.
        var restored = ctx.MakeRestoreTarget("latest");
        await fixture.Engine.RestoreFilesAsync(backup, source, drive, "default", after[^1].Number, new[] { "notes.txt" }, restored, null, ct);
        Assert.Equal("version 5", File.ReadAllText(Directory.EnumerateFiles(restored, "notes.txt", SearchOption.AllDirectories).Single()));
        ctx.Report.RecordNote("Revisions", $"5 before; 4 after Destinations' Prune keeping 30 days (revision 1 older); 2 after the backup's own Prune keeping 30 days with now later (revisions 2 and 3 older). The latest restores as «version 5». Retention rule unchanged (keep the latest 10).");
    }
}
