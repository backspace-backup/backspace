using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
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
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>U367 (owner, 23 December 2026: "ALL"), the four improvements to
/// Restore files: an earlier computer's revisions in the folder's own list,
/// with when they end; what a destination held shown at once while it
/// answers or when it is away; and why it can't be read in plain words, with
/// the button for it. Also on the older versions of a file, on Mount, and
/// after a restore that failed.</summary>
[Collection(ScenarioCollection.Name)]
public sealed class S157_DestinationAwayInRestore : ScenarioBase
{
    protected override string ScenarioName => "S157-destination-away-in-restore";
    [AvaloniaFact] public async Task Run_S157() => await Run();

    private static readonly DateTime Now = DateTime.UtcNow;
    private static string Id(char c) => new(c, 64);

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var documents = ctx.MakeSource("Documents", 1, 1000);
        var pictures = ctx.MakeSource("Pictures", 2, 1000);
        var oldDocuments = Path.Combine(ctx.SourcesDir, "old-account", "Documents");
        var drive = new Destination { Name = "Blue drive", Kind = DestinationKind.ExternalDrive, PathOrSubpath = "Backups", ExpectedVolumeLabel = "BLUE-DRIVE-S157" };
        var cloud = new Destination { Name = "My Dropbox", Kind = DestinationKind.DropboxAppScoped, PathOrSubpath = "Backups",
            OAuthTokenRef = ServiceLocator.Secrets.PutNew("s157", "made-up") };
        var backup = new Backup { Name = "S157 My folders", SourcePaths = { documents, pictures }, KeepPolicy = "7",
            Targets = { new BackupTarget { DestinationId = drive.Id, StorageName = "default" }, new BackupTarget { DestinationId = cloud.Id, StorageName = "default" } },
            EarlierComputers = { new EarlierComputer { Computer = "STUDY-PC", TakenOverUtc = Now.AddDays(-20), KeepUntilUtc = Now.AddMonths(5),
                Folders = { new EarlierFolder { Path = oldDocuments, MovedTo = documents } } } } };
        ServiceLocator.Config.Update(c => { c.Destinations.Add(drive); c.Destinations.Add(cloud); c.Backups.Add(backup); });

        RevisionSummary Here(int n, char id, double daysAgo) => new(n, Now.AddDays(-daysAgo), 120, 5_000_000) { SnapshotId = Id(id) };
        RevisionSummary There(int n, char id, double daysAgo) => Here(n, id, daysAgo) with { EarlierFolder = oldDocuments, MadeOn = "STUDY-PC" };
        IReadOnlyList<RevisionSummary> held = [Here(5, 'e', 2), Here(4, 'd', 3), There(3, 'c', 21), There(2, 'b', 28), There(1, 'a', 35)];
        IReadOnlyList<RevisionSummary> now = [Here(6, 'f', 0.1), .. held];
        IReadOnlyList<RevisionSummary> photos = [Here(2, '9', 2), Here(1, '8', 9)];

        var originalBrowser = ServiceLocator.Revisions;
        var engine = DispatchProxy.Create<IBackupEngine, HistoryProxy>();
        var proxy = (HistoryProxy)engine;
        proxy.Held = source => source == pictures ? new(Now.AddDays(-2), photos) : new(Now.AddDays(-2), held);
        SetBrowser(new RevisionBrowser(engine, ServiceLocator.Secrets));
        var lookEvery = RestoreViewModel.LookAgainEvery;
        RestoreViewModel.LookAgainEvery = TimeSpan.FromMilliseconds(100);
        var online = true;
        DestinationTrouble.OnlineOverride = () => online;
        Window? window = null;
        try
        {
            async Task<RestoreViewModel> Open(Destination destination, params string[] sources)
            {
                window?.Close();
                var vm = new RestoreViewModel { SelectedBackup = backup, SelectedDestination = destination, SelectedStorageName = "default",
                    SelectedSourcePath = sources[0], MultiSourceMode = sources.Length > 1 };
                foreach (var source in sources) vm.SourcesForBackup.Add(new SourcePickRow(source, vm));
                window = ctx.Driver.Show(new Window { Width = 1100, Height = 780, Content = new RestoreView { DataContext = vm } });
                vm.NextFromDestinationCommand.Execute(null);
                await Until(ctx, () => vm.CurrentStep == RestoreViewModel.Step.PickRevision);
                return vm;
            }

            // ---- 1. A destination that takes its time: what it held at once ----
            var slow = proxy.Answer = new();
            var vm = await Open(cloud, documents);
            await Until(ctx, () => vm.Revisions.Count == 5);
            Assert.True(vm.LoadingRevisions);
            Assert.True(vm.ShowingSavedRevisions);
            Assert.Equal(Id('e'), vm.SelectedRevision?.SnapshotId);
            Assert.False(Next(window!).IsEffectivelyEnabled);
            Assert.False(Trouble(window!).IsVisible);
            ctx.Snapshot(window!, "while the destination answers",
                "«My Dropbox» has not answered yet: its five last known revisions are already listed, the latest picked. Next stays disabled until its own list arrives.");
            // Someone picks an older one meanwhile: it stays picked when the list arrives with a newer revision.
            vm.SelectedRevision = vm.Revisions[2];
            slow.SetResult(now);
            await Until(ctx, () => !vm.LoadingRevisions);
            Assert.Equal(6, vm.Revisions.Count);
            Assert.Equal(Id('c'), vm.SelectedRevision?.SnapshotId);
            Assert.True(Next(window!).IsEffectivelyEnabled);

            // ---- 2. One history, and when the earlier computer's part ends ----
            var list = window!.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "RevisionList");
            Assert.Equal(Id('c'), ((RevisionSummary)list.SelectedItem!).SnapshotId); // highlighted too
            Assert.Equal(3, window.GetVisualDescendants().OfType<TextBlock>().Count(t => t.IsEffectivelyVisible && t.Inlines?.Text?.EndsWith("on STUDY-PC", StringComparison.Ordinal) == true));
            var keptUntil = EarlierComputers.Date(Now.AddMonths(5));
            Assert.Equal($"STUDY-PC's last revision (#3) is kept until {keptUntil}. Your keep settings decide about its other revisions, and about this one after that date.", vm.KeptNote);
            Assert.Single(Shown(window!, vm.KeptNote!));
            ctx.Snapshot(window!, "one history",
                "Documents' revisions in one list: #6 to #4 made on this computer, #3 to #1 «on STUDY-PC», the computer it replaced. Under the list, until when STUDY-PC's last revision is kept. #3, picked while the list was still loading, stays picked.");
            // The latest shown first gives way to a newer one when nobody picked.
            slow = proxy.Answer = new();
            vm = await Open(cloud, documents);
            await Until(ctx, () => vm.Revisions.Count == 5);
            slow.SetResult(now);
            await Until(ctx, () => !vm.LoadingRevisions);
            Assert.Equal(Id('f'), vm.SelectedRevision?.SnapshotId);

            // ---- 3. Its drive isn't connected ----
            proxy.Listed = 0;
            vm = await Open(drive, documents);
            await Until(ctx, () => !vm.LoadingRevisions && vm.LoadError is not null);
            Assert.Equal(0, proxy.Listed); // known without asking restic
            Assert.Equal($"The drive «BLUE-DRIVE-S157» isn't connected. Below is what it held on {EarlierComputers.Date(Now.AddDays(-2))}. You can restore from it once it can be read again.", vm.LoadError);
            Assert.Equal("Try again", Trouble(window!).ActionButton.Content);
            Assert.True(Trouble(window!).ActionButton.IsEffectivelyVisible);
            Assert.Equal(5, vm.Revisions.Count);
            Assert.False(Next(window!).IsEffectivelyEnabled);
            ctx.Snapshot(window!, "drive not connected",
                "The drive «BLUE-DRIVE-S157» isn't connected: said in plain words with a Try again button. Below it, the revisions the drive held two days ago; Next is disabled, as nothing can be restored without the drive.");
            // Without a list from before, the reason alone.
            var heldBefore = proxy.Held;
            proxy.Held = _ => null;
            vm = await Open(drive, documents);
            await Until(ctx, () => !vm.LoadingRevisions && vm.LoadError is not null);
            Assert.Equal("The drive «BLUE-DRIVE-S157» isn't connected.", vm.LoadError);
            Assert.Empty(vm.Revisions);
            proxy.Held = heldBefore;

            // ---- 4. No network, then it comes back: nobody presses anything ----
            online = false;
            proxy.Answer = null; proxy.Listing = _ => now;
            vm = await Open(cloud, documents);
            await Until(ctx, () => !vm.LoadingRevisions && vm.LoadError is not null);
            Assert.StartsWith("This computer isn't connected to a network. Below is what it held on ", vm.LoadError);
            ctx.Snapshot(window!, "no network", "No network: said so, with what «My Dropbox» held two days ago.");
            vm.SelectedRevision = vm.Revisions[1];
            online = true;
            await Until(ctx, () => vm.LoadError is null && !vm.LoadingRevisions);
            Assert.Equal(6, vm.Revisions.Count);
            Assert.Equal(Id('d'), vm.SelectedRevision?.SnapshotId);
            Assert.True(Next(window!).IsEffectivelyEnabled);
            ctx.Report.RecordNote("The network comes back", "The page read «My Dropbox» again by itself: six revisions, #4 still picked, Next enabled, the message gone.");

            // ---- 5. The sign-in has expired ----
            proxy.Listing = _ => throw new EngineAuthFailedException("couldn't fetch token: invalid_grant: maybe token expired?");
            vm = await Open(cloud, documents);
            await Until(ctx, () => !vm.LoadingRevisions && vm.LoadError is not null);
            Assert.StartsWith("The sign-in to Dropbox has expired or was withdrawn.", vm.LoadError);
            Assert.Equal("Sign in again", Trouble(window!).ActionButton.Content);
            Assert.False(Next(window!).IsEffectivelyEnabled);
            ctx.Snapshot(window!, "sign in again", "The sign-in to Dropbox has expired: the message has the button Sign in again.");

            // ---- 6. The button reads again ----
            proxy.Listing = _ => throw new InvalidOperationException("Fatal: made-up failure");
            vm = await Open(cloud, documents);
            await Until(ctx, () => !vm.LoadingRevisions && vm.LoadError is not null);
            Assert.Contains("made-up failure", vm.LoadError);
            proxy.Listing = _ => now;
            Click(window!, Trouble(window!).ActionButton);
            await Until(ctx, () => vm.LoadError is null && !vm.LoadingRevisions);
            Assert.Equal(6, vm.Revisions.Count);
            Assert.False(Trouble(window!).IsVisible);

            // ---- The files step: the drive is unplugged while the revision is read ----
            proxy.Folder = folder => folder.Length == 0
                ? [new("Letters", true, 0, Now), new("notes.txt", false, 120, Now)] : [new("one.txt", false, 80, Now)];
            var unplugged = true;
            proxy.Tree = () => unplugged ? throw new InvalidOperationException("dial tcp: lookup api.dropboxapi.com: no such host")
                : [new("Letters", true, 0, Now), new("Letters/one.txt", false, 80, Now), new("notes.txt", false, 120, Now)];
            vm.SelectedRevision = vm.Revisions[0];
            Click(window!, Next(window!));
            await Until(ctx, () => vm.CurrentStep == RestoreViewModel.Step.PickFiles && vm.FileTree?.ReadError is not null);
            Assert.Equal("«My Dropbox» can't be reached. Check this computer's connection.", vm.FileTree!.ReadError);
            Assert.Equal("Try again", Trouble(window!).ActionButton.Content);
            Assert.False(vm.FileTree.IsReading);
            Assert.Equal("", vm.FileTree.ReadingStatus);
            vm.FileTree.Rows.Single(r => r.Name == "notes.txt").IsChecked = true;
            await ctx.Driver.PumpAsync(60);
            ctx.Snapshot(window!, "files step, reading cut short",
                "What do you want to restore?: the connection went while the revision was read. The folder's own items are there and notes.txt can be ticked; the reason has a Try again button.");
            online = false; // still away: nothing on screen is lost by pressing it
            Click(window!, Trouble(window!).ActionButton);
            await ctx.Driver.PumpAsync(300);
            Assert.True(vm.FileTree.Rows.Single(r => r.Name == "notes.txt").IsChecked);
            Assert.NotNull(vm.FileTree.ReadError);
            online = true; unplugged = false;
            Click(window!, Trouble(window!).ActionButton);
            await Until(ctx, () => vm.FileTree is { IsComplete: true, ReadError: null });
            Assert.Equal(RestoreViewModel.Step.PickFiles, vm.CurrentStep);
            Assert.True(vm.FileTree!.Rows.Single(r => r.Name == "notes.txt").IsChecked); // still ticked
            Assert.Equal(1, vm.SelectedFilesCount);
            Assert.False(Trouble(window!).IsVisible);

            // ---- 7. Several sources ----
            vm = await Open(drive, documents, pictures);
            await Until(ctx, () => !vm.LoadingRevisions && vm.LoadError is not null);
            Assert.Equal(2, vm.MultiSourceRevisions.Count);
            Assert.All(vm.MultiSourceRevisions, r => Assert.True(r.HasRevisions));
            Assert.StartsWith("The drive «BLUE-DRIVE-S157» isn't connected. Below is what it held on ", vm.LoadError);
            Assert.False(vm.CanContinueMultiSource);
            Assert.False(Next(window!).IsEffectivelyEnabled);
            Assert.Null(vm.MultiSourceRevisions[1].KeptNote);
            Assert.Single(Shown(window!, vm.MultiSourceRevisions[0].KeptNote!));
            ctx.Snapshot(window!, "several sources, drive not connected",
                "Documents and Pictures, with what the drive held two days ago, and one message for both. Under Documents, until when STUDY-PC's last revision is kept.");
            proxy.Listing = source => source == pictures ? photos : now;
            vm = await Open(cloud, documents, pictures);
            await Until(ctx, () => !vm.LoadingRevisions);
            Assert.Null(vm.LoadError);
            Assert.Equal(6, vm.MultiSourceRevisions[0].SelectedRevision!.Value.Number);
            Assert.True(Next(window!).IsEffectivelyEnabled);
            // STUDY-PC's last one picked, then the sign-in expires before the restore.
            vm.MultiSourceRevisions[0].SelectedRevision = vm.MultiSourceRevisions[0].AvailableRevisions[3];
            await ctx.Driver.PumpAsync(100);
            ctx.Snapshot(window!, "several sources, an earlier computers revision", "Both sources with their own revisions; for Documents, #3 «on STUDY-PC» is picked.");
            Click(window!, Next(window!));
            await Until(ctx, () => vm.CurrentStep == RestoreViewModel.Step.PickTarget);
            vm.TargetOriginalSource = false;
            var target = vm.CustomTargetPath = ctx.MakeRestoreTarget("several");
            proxy.Listing = _ => throw new EngineAuthFailedException("couldn't fetch token: invalid_grant: maybe token expired?");
            await vm.NextFromTargetCommand.ExecuteAsync(null);
            await Until(ctx, () => vm.CurrentStep == RestoreViewModel.Step.Summary);
            Assert.Equal("Restore failed", vm.SummaryHeading);
            Assert.Equal("The sign-in to Dropbox has expired or was withdrawn.", vm.SummaryDetails);
            var retry = window!.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RetryRestoreButton");
            Assert.Equal("Sign in again", retry.Content);
            ctx.Snapshot(window!, "restore failed, sign in again", "A restore of both sources that found the sign-in to Dropbox expired: the reason on the right and the button Sign in again.");

            // ---- 8. The older versions of one file ----
            var versions = (TestHelpers.InMemoryBackupEngine)ServiceLocator.Engine;
            versions.ListingFails = _ => new EngineAuthFailedException("couldn't fetch token: invalid_grant: maybe token expired?");
            var item = new ItemVersionsViewModel(Path.Combine(documents, "report.txt"), backup, documents, _ => Task.CompletedTask);
            vm = new RestoreViewModel { ItemVersions = item, CurrentStep = RestoreViewModel.Step.ItemVersions };
            item.SelectedDestination = item.Destinations.Single(d => d.Id == drive.Id);
            window!.Close();
            window = ctx.Driver.Show(new Window { Width = 1100, Height = 780, Content = new RestoreView { DataContext = vm } });
            await item.LoadAsync();
            await Until(ctx, () => !item.Loading);
            Assert.Equal("The drive «BLUE-DRIVE-S157» isn't connected.", item.LoadError);
            var callout = window.GetVisualDescendants().OfType<TroubleCallout>().Single(c => c.IsEffectivelyVisible);
            Assert.Equal("Try again", callout.ActionButton.Content);
            ctx.Snapshot(window, "older versions, drive not connected", "Restore an older version, with the drive not connected: the reason and Try again.");
            item.SelectedDestination = item.Destinations.Single(d => d.Id == cloud.Id);
            await Until(ctx, () => !item.Loading && item.LoadError?.StartsWith("The sign-in", StringComparison.Ordinal) == true);
            Assert.Equal("Sign in again", callout.ActionButton.Content);
            versions.ListingFails = null;

            // ---- 9. Mount ----
            var mount = new MountRevisionPickerViewModel(backup, (_, _) => Task.FromException<IReadOnlyList<RevisionSummary>>(new InvalidOperationException("not reached")));
            var picker = ctx.Driver.Show(new MountRevisionPickerWindow(mount));
            await Until(ctx, () => !mount.IsLoading);
            Assert.Equal("The drive «BLUE-DRIVE-S157» isn't connected.", mount.Error);
            Assert.False(mount.CanMount);
            Assert.True(picker.FindControl<TroubleCallout>("ErrorText")!.ActionButton.IsEffectivelyVisible);
            ctx.Snapshot(picker, "mount, drive not connected", "Mount, with the drive not connected: the reason and Try again.");
            picker.Close();
        }
        finally
        {
            window?.Close();
            SetBrowser(originalBrowser);
            RestoreViewModel.LookAgainEvery = lookEvery;
            DestinationTrouble.OnlineOverride = null;
        }
    }

    private static void SetBrowser(RevisionBrowser browser) => typeof(ServiceLocator).GetProperty(nameof(ServiceLocator.Revisions))!.SetValue(null, browser);
    private static TroubleCallout Trouble(Window window) => window.GetVisualDescendants().OfType<TroubleCallout>()
        .Where(c => c.Parent is Control { IsEffectivelyVisible: true }).OrderByDescending(c => c.IsEffectivelyVisible).First();
    private static List<TextBlock> Shown(Window window, string text) => window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && t.Text == text).ToList();
    private static Button Next(Window window) => window.GetVisualDescendants().OfType<Button>()
        .Single(b => b.IsEffectivelyVisible && b.Content?.ToString()?.StartsWith("Next", StringComparison.Ordinal) == true);
    private static async Task Until(ScenarioContext ctx, Func<bool> condition)
    {
        for (var n = 0; n < 250 && !condition(); n++) await ctx.Driver.PumpAsync(20);
        Assert.True(condition());
        await ctx.Driver.PumpAsync(60);
    }
    private static void Click(Window window, Control control)
    {
        window.UpdateLayout();
        var p = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(p, MouseButton.Left); window.MouseUp(p, MouseButton.Left);
    }

    public class HistoryProxy : DispatchProxy
    {
        /// <summary>What was saved of a source's history.</summary>
        public Func<string, SavedHistory?> Held = _ => null;
        /// <summary>When set, the next readings wait for it.</summary>
        public TaskCompletionSource<IReadOnlyList<RevisionSummary>>? Answer;
        public Func<string, IReadOnlyList<RevisionSummary>> Listing = _ => [];
        public Func<string, IReadOnlyList<RevisionDirEntry>>? Folder;
        public Func<IReadOnlyList<RevisionTreeNode>>? Tree;
        public int Listed;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case nameof(IBackupEngine.SavedHistoryOf): return Held((string)args![1]!);
                case nameof(IBackupEngine.ListHistoryAsync):
                    Listed++;
                    if (Answer is { } answer) return answer.Task;
                    try { return Task.FromResult(Listing((string)args![1]!)); }
                    catch (Exception ex) { return Task.FromException<IReadOnlyList<RevisionSummary>>(ex); }
                case nameof(IBackupEngine.ListSnapshotDirectoryAsync) when Folder is { } folder:
                    return Task.FromResult<IReadOnlyList<RevisionDirEntry>?>(folder((string)args![5]!));
                case nameof(IBackupEngine.ListSnapshotTreeAsync) when Tree is { } tree:
                    try
                    {
                        var nodes = tree();
                        ((Action<IReadOnlyList<RevisionTreeNode>>?)args![8])?.Invoke(nodes);
                        return Task.FromResult<IReadOnlyList<RevisionTreeNode>?>(nodes);
                    }
                    catch (Exception ex) { return Task.FromException<IReadOnlyList<RevisionTreeNode>?>(ex); }
                // The files read ahead of the picked revision: not under test.
                default:
                    if (method.ReturnType.IsGenericType && method.ReturnType.GetGenericTypeDefinition() == typeof(Task<>))
                        return typeof(Task).GetMethods().Single(m => m.Name == nameof(Task.FromException) && m.IsGenericMethod)
                            .MakeGenericMethod(method.ReturnType.GetGenericArguments()[0]).Invoke(null, [new InvalidOperationException("Not in this test: " + method.Name)]);
                    return method.ReturnType == typeof(void) ? null : throw new InvalidOperationException("Not in this test: " + method.Name);
            }
        }
    }
}
