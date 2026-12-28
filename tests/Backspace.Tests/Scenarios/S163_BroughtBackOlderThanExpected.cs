using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>U460 (owner, 28 December 2026): "make sure it shows a warning to
/// the user if it happens so he knows what got restored was not the version he
/// expected" and "make sure user will clearly know about this issue". Revision
/// #40 lacks six files, all ticked. accounts.xlsx is damaged in #39 and comes
/// from #38; cat.jpg from #38 too, as its folder can't be read in #39;
/// budget.xlsx comes from #39 as expected; the disk refuses plan.docx;
/// notes.txt is there already; old.pst is nowhere. The window's result names
/// each and why, and budget.xlsx isn't among them; the card and the history
/// say it too. Without old.pst and the like, all came back and it is still
/// "Restore needs attention".</summary>
[Collection(ScenarioCollection.Name)]
public sealed class S163_BroughtBackOlderThanExpected : ScenarioBase
{
    protected override string ScenarioName => "S163-brought-back-older-than-expected";

    [AvaloniaFact] public async Task Run_S163() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var source = ctx.MakeSource("Documents", 1, 1000);
        var dest = new Destination { Name = "Dropbox", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("d") };
        var backup = new Backup { Name = "Documents", SourcePaths = { source } };
        backup.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(dest); cfg.Backups.Add(backup); });

        var engine = DispatchProxy.Create<IBackupEngine, Troubled>();
        var fake = (Troubled)(object)engine;
        RevisionDirEntry[] Has(params string[] names) => names.Select(n => new RevisionDirEntry(n, false, 1, DateTime.UtcNow)).ToArray();
        fake.Folders[(39, "Finance")] = Has("accounts.xlsx", "budget.xlsx");
        fake.Folders[(38, "Finance")] = Has("accounts.xlsx", "budget.xlsx");
        fake.Folders[(38, "Photos")] = Has("cat.jpg");
        fake.Folders[(37, "Finance")] = Has("plan.docx");
        fake.Folders[(36, "Finance")] = Has("notes.txt");
        var previous = ServiceLocator.Engine;
        Swap(engine);
        RestoreViewModel? vm = null;
        Window? window = null;
        try
        {
            foreach (var (name, lacks) in new[] {
                ("all-back", new[] { "/Finance/accounts.xlsx", "/Finance/budget.xlsx", "/Photos/cat.jpg" }),
                ("some-back", new[] { "/Finance/accounts.xlsx", "/Finance/budget.xlsx", "/Photos/cat.jpg", "/Finance/plan.docx", "/Finance/notes.txt", "/Finance/old.pst" }) })
            {
                window?.Close();
                vm?.Dispose();
                vm = new RestoreViewModel { SelectedBackup = backup, SelectedDestination = dest, SelectedSourcePath = source,
                    SelectedStorageName = "default", CurrentStep = RestoreViewModel.Step.PickRevision };
                var view = new RestoreView { DataContext = vm };
                window = ctx.Driver.Show(new Window { Width = 1100, Height = 760, Content = view });
                var at = new DateTime(2026, 12, 15, 20, 0, 0, DateTimeKind.Utc);
                for (var n = 40; n >= 36; n--)
                    vm.Revisions.Add(new RevisionSummary(n, at.AddDays(n - 40), 2, 2) { SnapshotId = "s" + n,
                        NotRead = n == 40 ? lacks.Length : 0, NotReadItems = n == 40 ? lacks : [] });
                vm.SelectedRevision = vm.Revisions[0];
                await ctx.Driver.PumpAsync(100);
                await vm.NextFromRevisionCommand.ExecuteAsync(null);
                await Until(() => vm.CurrentStep == RestoreViewModel.Step.PickFiles && vm.FileTree is { IsComplete: true } tree && tree.NotSaved.Count == lacks.Length);
                await ctx.Driver.PumpAsync(100);
                view.FindControl<CheckBox>("AllMissingCheckBox")!.IsChecked = true;
                await ctx.Driver.PumpAsync(100);
                await vm.NextFromFilesCommand.ExecuteAsync(null);
                vm.TargetOriginalSource = false;
                vm.CustomTargetPath = ctx.MakeRestoreTarget(name);
                await ctx.Driver.PumpAsync(100);
                await vm.NextFromTargetCommand.ExecuteAsync(null);
                await Until(() => vm.CurrentStep == RestoreViewModel.Step.Summary);
                await ctx.Driver.PumpAsync(200);

                Assert.Equal("Restore needs attention", vm.SummaryHeading);
                var box = view.FindControl<Border>("RestoreSummaryWarning")!;
                Assert.True(box.IsEffectivelyVisible);
                var said = ((SelectableTextBlock)box.Child!).Text!;
                var sep = System.IO.Path.DirectorySeparatorChar;
                Assert.StartsWith("An older version was restored, because a newer copy could not be read:\n", said);
                Assert.Contains($"• Finance{sep}accounts.xlsx: from revision #38 (", said);
                Assert.Contains($"• Photos{sep}cat.jpg: from revision #38 (", said);
                Assert.Equal(2, said.Split("), not #39").Length - 1);
                Assert.DoesNotContain("budget.xlsx", said);  // the newest copy there is
                Assert.DoesNotContain("Some selected files were not restored", vm.SummaryDetails);
                var card = ServiceLocator.ActiveRestores.Sessions.Last();
                Assert.Contains($"An older version was restored, because a newer copy could not be read: Finance{sep}accounts.xlsx, Photos{sep}cat.jpg.", card.ErrorMessage);
                RunRecord? run = null;
                await Until(() => (run = ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).Where(r => r.Kind == RunKind.Restore).MaxBy(r => r.EndedUtc)) is { } r
                    && r.EndedUtc > DateTime.UtcNow.AddMinutes(-1) && r.Summary.StartsWith(name == "all-back" ? "3 restored" : "3 restored · 3 not"));
                Assert.Equal(BackupRunStatus.Warning, run!.Status);
                Assert.Contains("2 older than expected", run.Summary);
                if (name == "all-back")
                {
                    Assert.Equal((3, 3, 0), (vm.TotalFiles, vm.RestoredCount, vm.FailedCount));
                    Assert.DoesNotContain("Not brought back", said);
                    ctx.Snapshot(window, "1-older-than-expected", "All three files came back, two of them in an older version than the newest one there is: «Restore needs attention», 3 restored, 0 not restored, and an orange box naming accounts.xlsx and cat.jpg with the revision and date each came from. Before, this said «Restore complete».");
                    continue;
                }
                Assert.Equal((6, 3, 3), (vm.TotalFiles, vm.RestoredCount, vm.FailedCount));
                Assert.Contains("\n\nNot brought back from earlier revisions:\n", said);
                Assert.Contains($"• Finance{sep}plan.docx: could not be put in the target folder. There is not enough space on the disk.", said);
                Assert.Contains($"• Finance{sep}notes.txt: already in the target folder, left as it is", said);
                Assert.Contains($"• Finance{sep}old.pst: not in any of them", said);
                Assert.Contains("Not brought back from earlier revisions: ", card.ErrorMessage);
                ctx.Snapshot(window, "2-not-brought-back", "Three of six came back. The orange box names the two older versions, then the three that did not come back, each with why: no space on the disk, already in the target folder, in no earlier revision.");
            }
        }
        finally
        {
            window?.Close();
            vm?.Dispose();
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

    /// <summary>Revision #40 holds two files; what the earlier ones hold.</summary>
    public class Troubled : DispatchProxy
    {
        public Dictionary<(int, string), RevisionDirEntry[]> Folders = new();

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
                    var (revision, folder) = ((int)args![4]!, (string)args[5]!);
                    if ((revision, folder) == (39, "Photos")) ((Action?)args[8])?.Invoke(); // can't be read there
                    return Task.FromResult<IReadOnlyList<RevisionDirEntry>?>(Folders.GetValueOrDefault((revision, folder)));
                case nameof(IBackupEngine.RestoreFilesAsync):
                    var asked = ((IReadOnlyList<string>)args![5]!).Select(p => p.Trim('/')).ToArray();
                    if (asked.Contains("Finance/plan.docx"))
                        return Task.FromResult(new RestoreOpResult(1, 0, 0, 0, RestoreTerminalStatus.Error, "There is not enough space on the disk."));
                    var damaged = (int)args[4]! == 39 ? asked.Where(p => p.EndsWith("accounts.xlsx")).ToArray() : [];
                    var put = asked.Except(damaged).Where(p => !p.EndsWith("notes.txt")).ToHashSet();
                    return Task.FromResult(new RestoreOpResult(asked.Length, put.Count, 0, 0, put.Count == asked.Length ? RestoreTerminalStatus.Success : RestoreTerminalStatus.Warning, null)
                        { NotRestored = damaged, PutBack = put });
                default:
                    throw new InvalidOperationException("Unexpected engine operation: " + method.Name);
            }
        }
    }
}
