using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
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

/// <summary>U403 (owner, 16 December 2026): "Pause and progress: fixed.: Show
/// me what it looks like so I can confirm if it is reasonable." Revision #40
/// lacks three files; all three are ticked at once with the note's box, and
/// the restore looks for them in the 39 revisions before it, each read slowly
/// enough to see. The window while it looks, paused (nothing more is read),
/// and the summary.</summary>
[Collection(ScenarioCollection.Name)]
public sealed class S149_BringBackPauseAndProgress : ScenarioBase
{
    protected override string ScenarioName => "S149-bring-back-pause-and-progress";

    [AvaloniaFact] public async Task Run_S149() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var source = ctx.MakeSource("Documents", 1, 1000);
        var dest = new Destination { Name = "Dropbox", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("d") };
        var backup = new Backup { Name = "Documents", SourcePaths = { source } };
        backup.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(dest); cfg.Backups.Add(backup); });

        var engine = DispatchProxy.Create<IBackupEngine, SlowEarlier>();
        var fake = (SlowEarlier)(object)engine;
        // Two of the three are in revision #2; the third in none.
        fake.Folders[(2, "Finance")] = new[] { new RevisionDirEntry("accounts.xlsx", false, 1, DateTime.UtcNow), new RevisionDirEntry("budget.xlsx", false, 1, DateTime.UtcNow) };
        var previous = ServiceLocator.Engine;
        Swap(engine);
        var vm = new RestoreViewModel { SelectedBackup = backup, SelectedDestination = dest, SelectedSourcePath = source,
            SelectedStorageName = "default", CurrentStep = RestoreViewModel.Step.PickRevision };
        var view = new RestoreView { DataContext = vm };
        var window = ctx.Driver.Show(new Window { Width = 1100, Height = 760, Content = view });
        try
        {
            var at = new DateTime(2026, 12, 15, 20, 0, 0, DateTimeKind.Utc);
            for (var n = 40; n >= 1; n--)
                vm.Revisions.Add(new RevisionSummary(n, at.AddDays(n - 40), 2, 2) { SnapshotId = "s" + n,
                    NotRead = n == 40 ? 3 : 0, NotReadItems = n == 40 ? ["/Finance/accounts.xlsx", "/Finance/budget.xlsx", "/Finance/old.pst"] : [] });
            vm.SelectedRevision = vm.Revisions[0];
            await ctx.Driver.PumpAsync(100);
            await vm.NextFromRevisionCommand.ExecuteAsync(null);
            await Until(() => vm.CurrentStep == RestoreViewModel.Step.PickFiles);
            await ctx.Driver.PumpAsync(150);
            var tree = vm.FileTree!;
            await Until(() => tree.IsComplete);
            await ctx.Driver.PumpAsync(100);
            Assert.Equal(3, tree.NotSaved.Count);
            var all = view.FindControl<CheckBox>("AllMissingCheckBox")!;
            Assert.True(all.IsEffectivelyVisible);
            Assert.False(all.IsChecked);
            all.IsChecked = true;                        // the note's box: all three at once
            await ctx.Driver.PumpAsync(150);
            Assert.All(tree.NotSaved, m => Assert.True(tree.Ticks.Effective(m)));
            Assert.False(tree.Ticks.Effective("letter.txt"));
            Assert.False(tree.Ticks.Effective("Finance/report.docx"));
            Assert.Equal("3 items selected, to bring back from earlier revisions", tree.SelectionLabel);
            // The folder shows some of it ticked; opened, the three are first in it.
            var finance = tree.Rows.Single(r => r.Name == "Finance");
            Assert.Null(finance.IsChecked);
            finance.ToggleExpandCommand.Execute(null);
            await ctx.Driver.PumpAsync(150);
            Assert.Equal(new[] { "Finance", "Finance/accounts.xlsx", "Finance/budget.xlsx", "Finance/old.pst", "Finance/report.docx", "letter.txt" },
                tree.Rows.Select(r => r.Path));
            // Compact rows (U405), and a file's name ticks it as its box does.
            var rows = view.FindControl<ListBox>("FileList")!.GetVisualDescendants().OfType<ListBoxItem>().ToList();
            Assert.Equal(6, rows.Count);
            Assert.All(rows, row => Assert.InRange(row.Bounds.Height, 18, 36));
            var nameBox = window.GetVisualDescendants().OfType<CheckBox>().Single(c => c.DataContext is RestoreTreeRow { Path: "Finance/report.docx" });
            Assert.Contains(nameBox.GetVisualDescendants().OfType<TextBlock>(), b => b.Text == "report.docx");
            ctx.Snapshot(window, "1-all-missing-ticked", "Revision #40 as a tree: the orange note says 3 files couldn't be saved when it was made, each shown in its folder; its box «Bring all 3 back from earlier revisions» is ticked. Finance is open and half ticked: accounts.xlsx, budget.xlsx and old.pst first, marked Not saved and ticked; report.docx unticked; letter.txt unticked.");

            await vm.NextFromFilesCommand.ExecuteAsync(null);
            vm.TargetOriginalSource = false;
            vm.CustomTargetPath = ctx.MakeRestoreTarget("brought-back");
            await ctx.Driver.PumpAsync(100);
            var running = vm.NextFromTargetCommand.ExecuteAsync(null);
            await Until(() => fake.Listed.Count >= 4);
            await ctx.Driver.PumpAsync(250);
            Assert.StartsWith("Looking in earlier revisions for what #40 couldn't save: ", vm.RestorePhaseLabel);
            Assert.EndsWith(" of 39", vm.RestorePhaseLabel);
            ctx.Snapshot(window, "2-looking-in-earlier-revisions", "While it looks: the phase reads «Looking in earlier revisions for what #40 couldn't save: N of 39», N counting up as each earlier revision is read. Pause and Cancel are available.");

            vm.TogglePauseCommand.Execute(null);
            await Until(() => vm.IsRestorePaused);
            var read = fake.Listed.Count;
            await ctx.Driver.PumpAsync(1500);
            Assert.Equal(read, fake.Listed.Count);       // nothing more is read while paused
            Assert.Equal("Paused", vm.RestorePhaseLabel);
            ctx.Snapshot(window, "3-paused", "Paused: the phase reads «Paused», the button says Resume, and no further revision is read until it is pressed.");

            vm.TogglePauseCommand.Execute(null);
            await running;
            await Until(() => vm.CurrentStep == RestoreViewModel.Step.Summary);
            await ctx.Driver.PumpAsync(200);
            Assert.True(fake.Listed.Count > read);
            Assert.Contains("brought back from earlier revisions: 2 of 3", view.FindControl<TextBlock>("RestoreSummaryDetails")!.Text);
            // Counted with the restore: 3 asked for, 2 restored, 1 not (in no revision).
            Assert.Equal((3, 2, 1), (vm.TotalFiles, vm.RestoredCount, vm.FailedCount));
            ctx.Snapshot(window, "4-summary", "Resumed and done: Total 3, Restored 2, Not restored 1; the summary adds «Not saved in revision #40 and brought back from earlier revisions: 2 of 3»; the log names where each came from and that old.pst is in none of the 39 revisions before.");
        }
        finally
        {
            window.Close();
            vm.Dispose();
            Swap(previous);
        }

        async Task Until(Func<bool> ready)
        {
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (!ready()) { Assert.True(DateTime.UtcNow < deadline, "timed out"); await ctx.Driver.PumpAsync(40); }
        }
    }

    private static void Swap(IBackupEngine engine)
    {
        typeof(ServiceLocator).GetProperty(nameof(ServiceLocator.Engine), BindingFlags.Public | BindingFlags.Static)!
            .SetMethod!.Invoke(null, new object[] { engine });
        ServiceLocator.RebuildEngineDependents();
    }

    /// <summary>Revision #40 holds two files; every earlier revision takes a
    /// quarter of a second to read a folder.</summary>
    public class SlowEarlier : DispatchProxy
    {
        public Dictionary<(int, string), RevisionDirEntry[]> Folders = new();
        public List<(int Revision, string Folder)> Listed = new();

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case nameof(IBackupEngine.ListSnapshotFilesAsync):
                    return Task.FromResult<IReadOnlyList<RevisionFile>>(new[]
                    {
                        new RevisionFile("Finance/report.docx", 20_000, DateTime.UtcNow),
                        new RevisionFile("letter.txt", 3_000, DateTime.UtcNow),
                    });
                case nameof(IBackupEngine.ListSnapshotTreeAsync):
                    var nodes = new[]
                    {
                        new RevisionTreeNode("", true, 0, DateTime.UtcNow),
                        new RevisionTreeNode("Finance", true, 0, DateTime.UtcNow),
                        new RevisionTreeNode("Finance/report.docx", false, 20_000, DateTime.UtcNow),
                        new RevisionTreeNode("letter.txt", false, 3_000, DateTime.UtcNow),
                    };
                    (args![8] as Action<IReadOnlyList<RevisionTreeNode>>)?.Invoke(nodes);
                    return Task.FromResult<IReadOnlyList<RevisionTreeNode>?>(nodes);
                case nameof(IBackupEngine.ListSnapshotDirectoryAsync) when (int)args![4]! == 40:
                    // The revision shown: its top level, at once.
                    return Task.FromResult<IReadOnlyList<RevisionDirEntry>?>((string)args[5]! == ""
                        ? new[] { new RevisionDirEntry("Finance", true, 0, DateTime.UtcNow), new RevisionDirEntry("letter.txt", false, 3_000, DateTime.UtcNow) }
                        : new[] { new RevisionDirEntry("report.docx", false, 20_000, DateTime.UtcNow) });
                case nameof(IBackupEngine.ListSnapshotDirectoryAsync):
                    return Listing((int)args![4]!, (string)args[5]!, (CancellationToken)args[6]!);
                case nameof(IBackupEngine.RestoreFilesAsync):
                    var asked = (IReadOnlyList<string>)args![5]!;
                    var patterns = asked.Count;
                    return Task.FromResult(new RestoreOpResult(patterns, patterns, 0, 0, RestoreTerminalStatus.Success, null)
                        { NotRestored = [], PutBack = asked.Select(p => p.Trim('/')).ToHashSet() });
                default:
                    throw new InvalidOperationException("Unexpected engine operation: " + method.Name);
            }
        }

        private async Task<IReadOnlyList<RevisionDirEntry>?> Listing(int revision, string folder, CancellationToken ct)
        {
            await Task.Delay(250, ct);
            lock (Listed) Listed.Add((revision, folder));
            return Folders.TryGetValue((revision, folder), out var entries) ? entries : null;
        }
    }
}
