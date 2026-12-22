using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios.E2E;

/// <summary>
/// U405 (owner, 16 December 2026): "Please also benchmark the speed to show
/// revisions and then each step of the flow, and see all the optimizations
/// you can find to make it as fast as possible." Opt-in benchmark with the
/// real restic and a local repository: BACKSPACE_RESTORE_BENCHMARK=1 runs
/// it, BACKSPACE_RESTORE_BENCHMARK_FILES (default 20,000) and
/// BACKSPACE_RESTORE_BENCHMARK_REVISIONS (default 40) size it. Each step of
/// Restore is timed as the person sees it, in the window: from the click to
/// the list on screen. The timings go to the report and to timings.txt.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class E86_RestoreWizardSpeed : BackupE2EBase
{
    public E86_RestoreWizardSpeed(ITestOutputHelper output) : base(output) { }
    protected override string ScenarioName => "E86-restore-wizard-speed";
    [AvaloniaFact] public async Task Run_E86() => await Run();

    protected override async Task RunE2EAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        if (Environment.GetEnvironmentVariable("BACKSPACE_RESTORE_BENCHMARK") != "1")
            ctx.Skip("Opt-in benchmark: set BACKSPACE_RESTORE_BENCHMARK=1");
        var fileCount = int.TryParse(Environment.GetEnvironmentVariable("BACKSPACE_RESTORE_BENCHMARK_FILES"), out var f) ? f : 20_000;
        var revisionCount = int.TryParse(Environment.GetEnvironmentVariable("BACKSPACE_RESTORE_BENCHMARK_REVISIONS"), out var r) ? r : 40;
        using var deadline = TestHelpers.TestTime.Deadline(TimeSpan.FromMinutes(40));
        var ct = deadline.Token;
        var timings = new List<string>();
        void Note(string step, TimeSpan took)
        {
            var line = $"{step}: {took.TotalMilliseconds:0} ms";
            timings.Add(line);
            Output.WriteLine(line);
        }

        var source = Path.Combine(ctx.SourcesDir, "documents");
        for (var i = 0; i < fileCount; i++)
        {
            var folder = Path.Combine(source, $"folder-{i / 100:000}");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, $"file-{i:00000}.txt"), $"file {i} " + new string('x', 900));
        }
        var dest = new Destination { Name = "Local test repository", Kind = DestinationKind.LocalFolder,
            PathOrSubpath = ctx.MakeLocalDestination("repo"), Encrypted = true,
            StoragePasswordRef = ServiceLocator.Secrets.PutNew("e86", Guid.NewGuid().ToString("N")) };
        var backup = new Backup { Name = "Documents", SourcePaths = { source }, UseVss = false, VssDisabledAcknowledged = true,
            PruneSchedule = new BackupSchedule(), CheckSchedule = new BackupSchedule(),
            Targets = { new BackupTarget { DestinationId = dest.Id, StorageName = "default" } } };
        ServiceLocator.Config.Update(c => { c.Destinations.Add(dest); c.Backups.Add(backup); });
        var clock = Stopwatch.StartNew();
        for (var n = 0; n < revisionCount; n++)
        {
            for (var k = 0; k < 5; k++)
                File.WriteAllText(Path.Combine(source, $"folder-{(n * 5 + k) % (fileCount / 100):000}", $"file-{(n * 5 + k) * 100 % fileCount:00000}.txt"), $"edit {n}.{k}");
            Assert.Equal(BackupRunStatus.Success, (await fixture.Engine.BackupPruneCheckAsync(backup, source, dest, "default", ct)).Status);
        }
        Output.WriteLine($"{revisionCount} backups of {fileCount} files: {clock.Elapsed.TotalSeconds:0} s");

        // The engine alone, for comparison: one process each.
        clock.Restart();
        var listed = await fixture.Engine.ListSnapshotsAsync(backup, source, dest, "default", ct);
        Note("engine: list revisions (restic snapshots)", clock.Elapsed);
        Assert.Equal(revisionCount, listed.Count);

        for (var round = 1; round <= 2; round++)
        {
            var vm = new RestoreViewModel { SelectedBackup = backup, SelectedDestination = dest,
                SelectedSourcePath = source, SelectedStorageName = "default" };
            var view = new RestoreView { DataContext = vm };
            var window = ctx.Driver.Show(new Window { Width = 1100, Height = 820, Content = view });
            try
            {
                await ctx.Driver.PumpAsync(50);
                // 1. Next after the destination: until the revisions are on screen.
                clock.Restart();
                vm.NextFromDestinationCommand.Execute(null);
                await Until(() => !vm.LoadingRevisions && vm.Revisions.Count == revisionCount);
                await ctx.Driver.PumpAsync(1);
                Note($"round {round}: revisions on screen", clock.Elapsed);
                if (round == 1) ctx.Snapshot(window, "1-revisions", $"{revisionCount} revisions listed.");

                // 2. Next: until the revision's top level is on screen, then
                // until it has been read whole (folder sizes, the search).
                clock.Restart();
                await vm.NextFromRevisionCommand.ExecuteAsync(null);
                await Until(() => vm.CurrentStep == RestoreViewModel.Step.PickFiles && vm.FileTree is { Rows.Count: > 0 });
                await ctx.Driver.PumpAsync(1);
                Note($"round {round}: top level of the newest revision on screen ({vm.FileTree!.Rows.Count} folders)", clock.Elapsed);
                await Until(() => vm.FileTree!.IsComplete);
                Note($"round {round}: newest revision read whole ({vm.FileTree!.ReadingStatus})", clock.Elapsed);
                if (round == 1) ctx.Snapshot(window, "2-tree", "The newest revision as a tree: its folders with their file counts and sizes.");

                // 3. A folder opened, Select all, a search over everything, clearing it.
                clock.Restart();
                vm.FileTree!.Rows[0].ToggleExpandCommand.Execute(null);
                await Until(() => vm.FileTree.Rows.Count > fileCount / 100);
                await ctx.Driver.PumpAsync(1);
                Note($"round {round}: a folder opened", clock.Elapsed);
                clock.Restart();
                vm.SelectAllCommand.Execute(null);
                await ctx.Driver.PumpAsync(1);
                Note($"round {round}: Select all", clock.Elapsed);
                clock.Restart();
                vm.FileTree.SearchText = "file-0123";
                await vm.FileTree.SearchNowAsync();
                await ctx.Driver.PumpAsync(1);
                Note($"round {round}: search of all {fileCount} files ({vm.FileTree.SearchStatus})", clock.Elapsed);
                Assert.Equal(10, vm.FileTree.Hits.Count);
                if (round == 1) ctx.Snapshot(window, "3-search", "A search over the whole revision: the files found, each with its folder.");
                clock.Restart();
                vm.FileTree.SearchText = "";
                await ctx.Driver.PumpAsync(1);
                Note($"round {round}: search cleared", clock.Elapsed);

                // 4. Back, an older revision, Next: until its top level is on screen.
                vm.BackCommand.Execute(null);
                await ctx.Driver.PumpAsync(1);
                vm.SelectedRevision = vm.Revisions[revisionCount / 2];
                clock.Restart();
                await vm.NextFromRevisionCommand.ExecuteAsync(null);
                await Until(() => vm.CurrentStep == RestoreViewModel.Step.PickFiles && vm.FileTree is { Rows.Count: > 0 });
                await ctx.Driver.PumpAsync(1);
                Note($"round {round}: top level of an older revision on screen", clock.Elapsed);
                await Until(() => vm.FileTree!.IsComplete);
                Note($"round {round}: older revision read whole", clock.Elapsed);

                // 5. Back, another older revision, two seconds looking at the
                // list as a person would, then Next.
                vm.BackCommand.Execute(null);
                await ctx.Driver.PumpAsync(1);
                vm.SelectedRevision = vm.Revisions[revisionCount / 4];
                await ctx.Driver.PumpAsync(2000);
                clock.Restart();
                await vm.NextFromRevisionCommand.ExecuteAsync(null);
                await Until(() => vm.CurrentStep == RestoreViewModel.Step.PickFiles && vm.FileTree is { Rows.Count: > 0 });
                await ctx.Driver.PumpAsync(1);
                Note($"round {round}: top level of another older revision on screen, Next pressed 2 s after choosing it", clock.Elapsed);
                await Until(() => vm.FileTree!.IsComplete);
                Assert.Equal(fileCount, vm.FileTree!.FolderSize("")!.Value.Files);

                if (round == 2)
                {
                    // 6. The restore: one folder, from Restore to the summary.
                    vm.FileTree.Rows.Single(row => row.Name == "folder-007").IsChecked = true;
                    await vm.NextFromFilesCommand.ExecuteAsync(null);
                    Assert.Equal(100, vm.SelectedFilesCount);
                    vm.TargetOriginalSource = false;
                    vm.CustomTargetPath = ctx.MakeRestoreTarget("one-folder");
                    clock.Restart();
                    var running = vm.NextFromTargetCommand.ExecuteAsync(null);
                    await Until(() => vm.CurrentStep == RestoreViewModel.Step.Summary);
                    await running;
                    Note("restore of one folder (100 files): Restore to the summary", clock.Elapsed);
                    Assert.Equal(100, Directory.GetFiles(vm.CustomTargetPath, "*", SearchOption.AllDirectories).Length);
                }
            }
            finally { window.Close(); vm.Dispose(); }
        }
        var file = Path.Combine(ctx.ScreenshotsDir, "..", "timings.txt");
        File.WriteAllLines(file, timings);
        ctx.Report.RecordNote("Timings", string.Join("\n", timings));

        async Task Until(Func<bool> ready)
        {
            while (!ready()) { ct.ThrowIfCancellationRequested(); await ctx.Driver.PumpAsync(5); }
        }
    }
}
