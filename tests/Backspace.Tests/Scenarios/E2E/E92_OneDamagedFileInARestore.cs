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
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios.E2E;

/// <summary>
/// U452, U453, U458 and U459 (GitHub issue #4, 28 December 2026), with the real
/// restic: the stored data of one file in revision #3 is damaged. Restoring the
/// whole revision, or both its files, put nothing back: now the whole file is
/// restored, the damaged one is named and what is in its place stays. Bringing
/// both back beside revision #4, which lacks them, takes the whole one from #3
/// and looks for the damaged one in the revisions before. A failure to put a
/// brought-back file in place leaves the restore itself as it is.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class E92_OneDamagedFileInARestore : BackupE2EBase
{
    public E92_OneDamagedFileInARestore(ITestOutputHelper output) : base(output) { }
    protected override string ScenarioName => "E92-one-damaged-file-in-a-restore";
    [AvaloniaFact] public async Task Run_E92() => await Run();

    protected override async Task RunE2EAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        using var deadline = TestTime.Deadline(TimeSpan.FromMinutes(6));
        var ct = deadline.Token;
        async Task Until(Func<bool> ready) { while (!ready()) { ct.ThrowIfCancellationRequested(); await ctx.Driver.PumpAsync(30); } await ctx.Driver.PumpAsync(60); }
        var source = Path.Combine(ctx.SourcesDir, "documents");
        Directory.CreateDirectory(source);
        var dest = new Destination { Name = "Disk", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("disk"),
            Encrypted = true, StoragePasswordRef = ServiceLocator.Secrets.PutNew("e92", Guid.NewGuid().ToString("N")) };
        var backup = new Backup { Name = "Documents", SourcePaths = { source }, UseVss = false, VssDisabledAcknowledged = true,
            CheckSchedule = new BackupSchedule(), PruneSchedule = new BackupSchedule(),
            Targets = { new BackupTarget { DestinationId = dest.Id, StorageName = "default" } } };
        ServiceLocator.Config.Update(c => { c.Destinations.Add(dest); c.Backups.Add(backup); });
        var random = new Random(92);
        byte[] Bytes() { var b = new byte[700_000]; random.NextBytes(b); return b; }
        var data = Path.Combine(dest.PathOrSubpath, "data");
        HashSet<string> Packs() => !Directory.Exists(data) ? new() : Directory.GetFiles(data, "*", SearchOption.AllDirectories)
            .Where(p => new FileInfo(p).Length > 300_000).ToHashSet();
        async Task<string[]> BackUp()
        {
            var before = Packs();
            Assert.Equal(BackupRunStatus.Success, (await fixture.Engine.BackupPruneCheckAsync(backup, source, dest, "default", ct)).Status);
            return Packs().Except(before).ToArray();
        }
        // #1 budget as it was; #2 with letter; #3 budget edited; #4 neither.
        string budget = Path.Combine(source, "budget.xlsx"), letter = Path.Combine(source, "letter.docx");
        byte[] old = Bytes(), good = Bytes();
        File.WriteAllBytes(budget, old);
        await BackUp();
        File.WriteAllBytes(letter, good);
        await BackUp();
        File.WriteAllBytes(budget, Bytes());
        var pack = Assert.Single(await BackUp());
        File.Delete(budget); File.Delete(letter);
        File.WriteAllText(Path.Combine(source, "today.txt"), "today");
        await BackUp();
        PlatformTest.Overwrite(pack, new byte[] { 1, 2, 3 });
        var revisions = await fixture.Engine.ListSnapshotsAsync(backup, source, dest, "default", ct);
        string Id(int number) => revisions.Single(r => r.Number == number).SnapshotId!;

        // 1. An ordinary restore, of the whole revision and of the two files,
        // over files that are there.
        foreach (var files in new[] { Array.Empty<string>(), new[] { "budget.xlsx", "letter.docx" } })
        {
            var target = ctx.MakeRestoreTarget(files.Length == 0 ? "whole" : "chosen");
            File.WriteAllText(Path.Combine(target, "budget.xlsx"), "today's budget");
            File.WriteAllText(Path.Combine(target, "letter.docx"), "today's letter");
            var result = await fixture.Engine.RestoreFilesAsync(backup, source, dest, "default", 3, files.Length == 0 ? new[] { "" } : files, target, null, ct,
                expectedLeaves: files.Length == 0 ? null : files, expectedSnapshotId: Id(3));
            Assert.True(result.Status == RestoreTerminalStatus.Warning, $"{result.Status}: {result.ErrorMessage}\n{result.Diagnostics}");
            Assert.Equal((2, 1), (result.TotalFiles, result.FilesRestored));
            Assert.Equal(new[] { "budget.xlsx" }, result.NotRestored);
            Assert.Equal("Restored 1 file. 1 could not be restored: budget.xlsx. Anything already there was left as it is.", result.ErrorMessage);
            Assert.Equal(good, File.ReadAllBytes(Path.Combine(target, "letter.docx")));
            Assert.Equal("today's budget", File.ReadAllText(Path.Combine(target, "budget.xlsx")));
            Assert.Equal(2, Directory.GetFileSystemEntries(target).Length); // nothing temporary left
        }
        // Only the damaged one: nothing to restore, and that is a failure.
        var alone = ctx.MakeRestoreTarget("alone");
        var failed = await fixture.Engine.RestoreFilesAsync(backup, source, dest, "default", 3, new[] { "budget.xlsx" }, alone, null, ct,
            expectedLeaves: new[] { "budget.xlsx" }, expectedSnapshotId: Id(3));
        Assert.Equal((RestoreTerminalStatus.Error, 0), (failed.Status, failed.FilesRestored));
        Assert.Empty(Directory.GetFileSystemEntries(alone));

        // 2. Both brought back beside #4: letter from #3, budget from #2.
        RestoreRequest Back(string target, RestoreControl? control) => new() { Backup = backup, SourcePath = source, Destination = dest, StorageName = "default",
            Revision = 4, SnapshotId = Id(4), Files = new[] { "today.txt" }, IncludePatterns = new[] { "today.txt" }, TargetPath = target,
            BringBack = new[] { "/budget.xlsx", "/letter.docx" }, EarlierRevisions = revisions, Control = control };
        foreach (var control in new[] { null, new RestoreControl() })
        {
            var target = ctx.MakeRestoreTarget(control is null ? "back" : "back-with-pause");
            var log = new List<string>();
            var restore = new RestoreEngine(ServiceLocator.Config, fixture.Engine, ServiceLocator.Secrets);
            restore.Log += log.Add;
            var outcome = await restore.RunAsync(Back(target, control), ct);
            control?.Complete(cancelled: false);
            Assert.True(outcome.BroughtBack == 2, string.Join("\n", log));
            // All back, and a warning: budget.xlsx is not the version of #3 (U460).
            Assert.Equal((3, 3, 0, RestoreTerminalStatus.Warning), (outcome.TotalFiles, outcome.RestoredCount, outcome.FailedCount, outcome.TerminalStatus));
            Assert.Equal(("budget.xlsx", 2, 3), outcome.OlderCopies.Select(c => (c.Path, c.Revision, c.Newer)).Single());
            Assert.Empty(outcome.NotBroughtBack);
            Assert.Equal(good, File.ReadAllBytes(Path.Combine(target, "letter.docx")));
            Assert.Equal(old, File.ReadAllBytes(Path.Combine(target, "budget.xlsx")));
            Assert.Equal("today", File.ReadAllText(Path.Combine(target, "today.txt")));
            Assert.Contains("[restore] budget.xlsx: in revision #3, but its copy could not be read there; looking in the revisions before it", log);
            Assert.Contains("[restore] budget.xlsx: brought back from revision #2 (", string.Join("\n", log));
        }

        // 3. The window: the summary names the damaged file.
        var shown = ctx.MakeRestoreTarget("window");
        var vm = new RestoreViewModel { SelectedBackup = backup, SelectedDestination = dest, SelectedSourcePath = source, SelectedStorageName = "default" };
        var view = new RestoreView { DataContext = vm };
        var window = ctx.Driver.Show(new Window { Width = 1100, Height = 760, Content = view });
        try
        {
            vm.NextFromDestinationCommand.Execute(null);
            await Until(() => !vm.LoadingRevisions && vm.CanContinueFromRevision);
            vm.SelectedRevision = vm.Revisions.Single(r => r.Number == 3);
            await vm.NextFromRevisionCommand.ExecuteAsync(null);
            await Until(() => vm.CurrentStep == RestoreViewModel.Step.PickFiles && vm.FileTree is { IsComplete: true });
            vm.SelectAllCommand.Execute(null);
            await vm.NextFromFilesCommand.ExecuteAsync(null);
            await Until(() => vm.CurrentStep == RestoreViewModel.Step.PickTarget);
            vm.TargetOriginalSource = false;
            vm.CustomTargetPath = shown;
            await ctx.Driver.PumpAsync(100);
            await vm.NextFromTargetCommand.ExecuteAsync(null);
            await Until(() => vm.CurrentStep == RestoreViewModel.Step.Summary);
            Assert.Equal("Restore needs attention", vm.SummaryHeading);
            Assert.Contains("1 could not be restored: budget.xlsx", vm.SummaryDetails);
            Assert.Equal(new[] { "letter.docx" }, Directory.GetFileSystemEntries(shown).Select(Path.GetFileName));
            ctx.Snapshot(window, "1-one-damaged-file", "Revision #3 holds budget.xlsx, whose stored data is damaged, and letter.docx. The restore ends with «Restore needs attention»: 1 restored, 1 not restored, and names budget.xlsx. Before, nothing was restored.");

            // 4. A restore that can't start ends on the page at once, with its
            // alert still open: that one ends when the person closes it (U463).
            var elsewhere = ctx.MakeRestoreTarget("elsewhere");
            var link = Path.Combine(ctx.RootDir, "link");
            PlatformTest.LinkFolder(link, elsewhere);
            var told = 0;
            var closed = new TaskCompletionSource();
            ServiceLocator.Notifier.DurableDelivery = _ => { told++; return closed.Task; };
            try
            {
                vm.CurrentStep = RestoreViewModel.Step.PickTarget;
                vm.CustomTargetPath = Path.Combine(link, "inside");
                await ctx.Driver.PumpAsync(100);
                var running = vm.NextFromTargetCommand.ExecuteAsync(null);
                await Until(() => vm.CurrentStep == RestoreViewModel.Step.Summary && told > 0 && running.IsCompleted);
                Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
            }
            finally { ServiceLocator.Notifier.DurableDelivery = null; closed.TrySetResult(); Directory.Delete(link); }
        }
        finally { window.Close(); vm.Dispose(); }
    }
}
