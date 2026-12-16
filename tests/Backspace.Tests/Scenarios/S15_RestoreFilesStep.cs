using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// Restore wizard step 4 — pick files. Three states snapshot:
///   • Empty file list (after a load that returned zero files —
///     covers the dim placeholder text below the search box).
///   • Populated with ~30 synthetic rows, none selected.
///   • Same list with half checked + a search filter applied
///     (so the bottom-bar selected-count text re-renders).
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S15_RestoreFilesStep : ScenarioBase
{
    protected override string ScenarioName => "S15-restore-files-step";

    [AvaloniaFact] public async Task Run_S15() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var dest = new Destination { Name = "Local", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("d") };
        var backup = new Backup { Name = "FilesTest", SourcePaths = { ctx.MakeSource("src", seed: 1, targetBytes: 100_000) } };
        backup.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(dest); cfg.Backups.Add(backup); });

        var vm = new RestoreViewModel
        {
            SelectedBackup = backup,
            SelectedDestination = dest,
            SelectedSourcePath = backup.SourcePaths[0],
            MultiSourceMode = false,
        };
        vm.SourcesForBackup.Add(new SourcePickRow(backup.SourcePaths[0], vm, isSelected: true));
        vm.DestinationsForBackup.Add(dest);
        vm.SelectedRevision = new RevisionSummary(1, DateTime.UtcNow.AddHours(-1), 30, 0);

        var view = new RestoreView { DataContext = vm };
        var host = new Avalonia.Controls.Window { Width = 1100, Height = 820, Content = view };
        ctx.Driver.Show(host);

        // Empty.
        vm.CurrentStep = RestoreViewModel.Step.PickFiles;
        ctx.Driver.Pump();
        ctx.Snapshot(host, "files step empty",
            "Empty file list (synthetic) — Select all / Clear visible.");

        // 30 synthetic files in five folders, shown as a tree.
        var dirs = new[] { "Documents", "Photos", "Music", "Code/backspace", "Code/notes-app" };
        var exts = new[] { "txt", "md", "jpg", "png", "csv" };
        var rng  = new Random(1);
        var nodes = new List<RevisionTreeNode>();
        for (int i = 0; i < 30; i++)
        {
            var p = $"{dirs[i % dirs.Length]}/file_{i:D3}.{exts[i % exts.Length]}";
            nodes.Add(new RevisionTreeNode(p, false, rng.Next(1024, 5_000_000), DateTime.UtcNow.AddDays(-i)));
        }
        var tree = vm.ShowTree(nodes);
        ctx.Driver.Pump();
        await tree.RevealAsync("Photos/file_001.md");
        ctx.Driver.Pump();
        ctx.Snapshot(host, "files step populated none-selected",
            "Folders with their file counts and sizes; Photos open; nothing ticked, Next greyed.");

        // A folder ticked, one file in it left out, and a search.
        tree.Rows.First(r => r.Name == "Photos").IsChecked = true;
        tree.Rows.First(r => r.Name == "file_001.md").IsChecked = false;
        Assert.Null(tree.Rows.First(r => r.Name == "Photos").IsChecked);   // some of it
        Assert.Equal(5, vm.SelectedFilesCount);
        tree.SearchText = "file_00";
        await tree.SearchNowAsync();
        ctx.Driver.Pump();
        // Next is live with something ticked (its colour fades in).
        Assert.True(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(host).OfType<Avalonia.Controls.Button>()
            .Single(b => b.Name == "NextFromFiles").IsEffectivelyEnabled);
        await ctx.Driver.PumpAsync(400);
        ctx.Snapshot(host, "files step half-selected with-filter",
            "Search for 'file_00': the ten files found, each in its folder, open; Photos partly ticked; the count counts every ticked file.");

        host.Close();
    }
}
