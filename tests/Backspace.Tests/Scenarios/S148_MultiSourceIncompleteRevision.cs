using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>U403 (owner, 15 December 2026), on restoring several sources at
/// once: "Show me what the flow looks like so I can decide it it is
/// appropriate or a gap." Two sources, the latest revision of one incomplete:
/// the revision step offers, under that source, to bring back what it lacks
/// (owner, 16 December 2026: "It should be made simple"); the other source,
/// complete, offers nothing; choosing the earliest revision, nothing to look in.</summary>
[Collection(ScenarioCollection.Name)]
public sealed class S148_MultiSourceIncompleteRevision : ScenarioBase
{
    protected override string ScenarioName => "S148-multi-source-incomplete-revision";

    [AvaloniaFact] public async Task Run_S148() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var documents = ctx.MakeSource("Documents", 1, 1000);
        var pictures = ctx.MakeSource("Pictures", 2, 1000);
        var dest = new Destination { Name = "Dropbox", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("d") };
        var backup = new Backup { Name = "My folders", SourcePaths = { documents, pictures } };
        backup.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(dest); cfg.Backups.Add(backup); });

        var vm = new RestoreViewModel { SelectedBackup = backup, SelectedDestination = dest, MultiSourceMode = true };
        vm.SourcesForBackup.Add(new SourcePickRow(documents, vm));
        vm.SourcesForBackup.Add(new SourcePickRow(pictures, vm));
        var at = new DateTime(2026, 12, 15, 20, 0, 0, DateTimeKind.Utc);
        vm.MultiSourceRevisions.Add(new MultiSourceRevisionRow(documents, new[]
        {
            new RevisionSummary(12, at, 0, 0) { SnapshotId = "d12", NotRead = 1, NotReadItems = ["/Finance/accounts.xlsx"] },
            new RevisionSummary(11, at.AddDays(-1), 0, 0) { SnapshotId = "d11" },
        }));
        vm.MultiSourceRevisions.Add(new MultiSourceRevisionRow(pictures, new[] { new RevisionSummary(12, at, 0, 0) { SnapshotId = "p12" } }));
        vm.CurrentStep = RestoreViewModel.Step.PickRevision;
        var view = new RestoreView { DataContext = vm };
        var window = ctx.Driver.Show(new Window { Width = 1100, Height = 720, Content = view });
        await ctx.Driver.PumpAsync(200);
        Assert.True(vm.IsStepPickRevisionPerSource);
        Assert.False(vm.IsStepPickOneRevision);
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == "Incomplete: 1 not saved");
        var offers = window.GetVisualDescendants().OfType<CheckBox>().Where(c => c.Name == "SourceBringBack" && c.IsEffectivelyVisible).ToList();
        Assert.Same(vm.MultiSourceRevisions[0], Assert.Single(offers).DataContext);
        Assert.False(offers[0].IsChecked);
        ctx.Snapshot(window, "1-revision-per-source", "Two sources: Documents' latest (#12) carries «Incomplete: 1 not saved», and under it an unticked box «Also bring back the item this revision couldn't save (another program had it open, or access was denied), from an earlier revision». Pictures, complete, has no box.");
        vm.MultiSourceRevisions[0].BringBackMissing = true;
        vm.MultiSourceRevisions[0].SelectedRevision = vm.MultiSourceRevisions[0].AvailableRevisions[1];
        await ctx.Driver.PumpAsync(100);
        Assert.False(vm.MultiSourceRevisions[0].CanBringBack);    // #11: nothing before it
        Assert.False(vm.MultiSourceRevisions[0].BringBackMissing);
        vm.MultiSourceRevisions[0].SelectedRevision = vm.MultiSourceRevisions[0].AvailableRevisions[0];

        vm.CurrentStep = RestoreViewModel.Step.PickTarget;
        await ctx.Driver.PumpAsync(200);
        Assert.Null(vm.FileTree);
        ctx.Snapshot(window, "2-last-step", "The last step: where the files go and how; the choice to bring back what a revision lacks was made per source on the step before.");
        window.Close();
        vm.Dispose();
    }
}
