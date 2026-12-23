using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Scenarios.E2E;

/// <summary>U367 (owner, 23 December 2026: "ALL"), with the real engine: the
/// destination's folder goes away and comes back while Restore files is open.
/// What it held stays listed, the page reads it again by itself once it is
/// back, and a restore that failed for it says so in plain words and goes on
/// from Try again with everything chosen as it was.</summary>
[Collection(ScenarioCollection.Name)]
public sealed class E90_RestoreWithTheDestinationAway : BackupE2EBase
{
    public E90_RestoreWithTheDestinationAway(ITestOutputHelper output) : base(output) { }
    protected override string ScenarioName => "E90-restore-with-the-destination-away";
    [AvaloniaFact] public async Task Run_E90() => await Run();

    protected override async Task RunE2EAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        using var deadline = TestHelpers.TestTime.Deadline(TimeSpan.FromMinutes(6));
        var ct = deadline.Token;
        async Task Until(Func<bool> ready) { while (!ready()) { ct.ThrowIfCancellationRequested(); await ctx.Driver.PumpAsync(30); } await ctx.Driver.PumpAsync(60); }

        var source = Path.Combine(ctx.SourcesDir, "Documents");
        Directory.CreateDirectory(Path.Combine(source, "Letters"));
        File.WriteAllText(Path.Combine(source, "Letters", "one.txt"), "letter one");
        File.WriteAllText(Path.Combine(source, "notes.txt"), "notes");
        var repository = ctx.MakeLocalDestination("disk");
        var away = repository + "-away";
        var destination = new Destination { Name = "Disk", Kind = DestinationKind.LocalFolder, PathOrSubpath = repository,
            Encrypted = true, StoragePasswordRef = ServiceLocator.Secrets.PutNew("e90", Guid.NewGuid().ToString("N")) };
        var backup = new Backup { Name = "E90 Documents", SourcePaths = { source }, UseVss = false, VssDisabledAcknowledged = true,
            CheckSchedule = new BackupSchedule(), PruneSchedule = new BackupSchedule(),
            Targets = { new BackupTarget { DestinationId = destination.Id, StorageName = "default" } } };
        ServiceLocator.Config.Update(c => { c.Destinations.Add(destination); c.Backups.Add(backup); });
        for (var n = 1; n <= 2; n++)
        {
            File.WriteAllText(Path.Combine(source, "notes.txt"), "notes, version " + n);
            Assert.Equal(BackupRunStatus.Success, (await fixture.Engine.BackupPruneCheckAsync(backup, source, destination, "default", ct)).Status);
            await Task.Delay(1100, ct);
        }

        var lookEvery = RestoreViewModel.LookAgainEvery;
        RestoreViewModel.LookAgainEvery = TimeSpan.FromMilliseconds(200);
        var vm = new RestoreViewModel { SelectedBackup = backup, SelectedDestination = destination, SelectedSourcePath = source, SelectedStorageName = "default" };
        var window = ctx.Driver.Show(new Window { Width = 1100, Height = 800, Content = new RestoreView { DataContext = vm } });
        try
        {
            // ---- The destination away: never read by this page, its two revisions listed all the same ----
            Directory.Move(repository, away);
            vm.NextFromDestinationCommand.Execute(null);
            await Until(() => !vm.LoadingRevisions && vm.LoadError is not null);
            Assert.StartsWith($"The folder {repository} can't be found. Below is what it held on {EarlierComputers.Date(DateTime.UtcNow)}.", vm.LoadError);
            Assert.Equal(new[] { 2, 1 }, vm.Revisions.Select(r => r.Number));
            Assert.False(vm.CanContinueFromRevision);
            ctx.Snapshot(window, "destination away", "The destination's folder can't be found: its two revisions, as the backups made here left them, are listed under the reason; Next is disabled.");
            vm.SelectedRevision = vm.Revisions[1];

            // ---- It comes back: read again without a click ----
            Directory.Move(away, repository);
            await Until(() => vm.LoadError is null && !vm.LoadingRevisions);
            Assert.True(vm.CanContinueFromRevision);
            Assert.Equal(1, vm.SelectedRevision?.Number);
            ctx.Snapshot(window, "destination back", "The folder is back: read again by itself, #1 still picked, Next enabled.");

            // ---- Away again just before the restore ----
            await vm.NextFromRevisionCommand.ExecuteAsync(null);
            await Until(() => vm.CurrentStep == RestoreViewModel.Step.PickFiles && vm.FileTree is { IsComplete: true });
            vm.SelectAllCommand.Execute(null);
            await vm.NextFromFilesCommand.ExecuteAsync(null);
            vm.TargetOriginalSource = false;
            var target = vm.CustomTargetPath = ctx.MakeRestoreTarget("back");
            Directory.Move(repository, away);
            await vm.NextFromTargetCommand.ExecuteAsync(null);
            await Until(() => vm.CurrentStep == RestoreViewModel.Step.Summary);
            Assert.Equal("Restore failed", vm.SummaryHeading);
            Assert.Equal($"The folder {repository} can't be found.", vm.SummaryDetails);
            var retry = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RetryRestoreButton");
            Assert.True(retry.IsEffectivelyVisible);
            Assert.Equal("Try again", retry.Content);
            ctx.Snapshot(window, "restore failed", "A restore started with the destination away: Restore failed, the reason in plain words on the right, restic's own words in the log, and Try again.");

            // ---- Try again: the last step, everything as chosen ----
            Directory.Move(away, repository);
            var p = retry.TranslatePoint(new Point(retry.Bounds.Width / 2, retry.Bounds.Height / 2), window)!.Value;
            window.MouseDown(p, MouseButton.Left); window.MouseUp(p, MouseButton.Left);
            await Until(() => vm.CurrentStep == RestoreViewModel.Step.PickTarget);
            Assert.Equal(target, vm.CustomTargetPath);
            Assert.False(vm.TargetOriginalSource);
            await vm.NextFromTargetCommand.ExecuteAsync(null);
            await Until(() => vm.CurrentStep == RestoreViewModel.Step.Summary);
            Assert.Equal("Restore complete", vm.SummaryHeading);
            Assert.False(retry.IsEffectivelyVisible);
            Assert.Equal("notes, version 1", File.ReadAllText(Path.Combine(target, "notes.txt")));
            Assert.Equal("letter one", File.ReadAllText(Path.Combine(target, "Letters", "one.txt")));
            ctx.Snapshot(window, "restored after trying again", "After Try again and Restore: complete, both files of revision #1 are in the chosen folder.");

            // ---- A destination read by nobody yet, away: the reason alone ----
            var never = new Destination { Name = "Never read", Kind = DestinationKind.LocalFolder, PathOrSubpath = repository + "-never", Encrypted = true, StoragePasswordRef = destination.StoragePasswordRef };
            Assert.Null(ServiceLocator.Revisions.SavedHistoryOf(backup, source, never, "default"));
        }
        finally
        {
            if (Directory.Exists(away) && !Directory.Exists(repository)) Directory.Move(away, repository);
            RestoreViewModel.LookAgainEvery = lookEvery;
            window.Close();
            vm.Dispose();
        }
    }
}
