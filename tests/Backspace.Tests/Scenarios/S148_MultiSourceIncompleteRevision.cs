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
/// the revision step and the last step, as they are.</summary>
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
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == "Incomplete: 1 not read");
        ctx.Snapshot(window, "1-revision-per-source", "Two sources: each row shows the revision to restore; Documents' latest (#12) carries «Incomplete: 1 not read». Hovering it gives the note with accounts.xlsx. No list of files follows: every file of each source's revision is restored.");

        vm.CurrentStep = RestoreViewModel.Step.PickTarget;
        await ctx.Driver.PumpAsync(200);
        Assert.False(vm.HasMissingFiles);
        ctx.Snapshot(window, "2-last-step", "The last step: where the files go and how. Nothing offers to bring accounts.xlsx back from #11: with several sources there is no list of files to tick it in.");
        window.Close();
        vm.Dispose();
    }
}
