using System;
using System.Collections.Generic;
using System.IO;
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

/// <summary>
/// U355 part 2 and U367 (owner, 10 December 2026: "how do we ensure the last
/// backup doesn't stay forever (and user won't realize it is taking up
/// space)?", then "6 months is good"). After Make this my computer, the
/// backup's card says until when the earlier computer's last backup is kept
/// and how much its files hold, with Keep longer and Stop keeping it; two
/// weeks before the end it says what happens then, and a notification says
/// it once. Restore files offers the earlier computer's folder that is not on
/// this computer.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S140_EarlierComputerOnTheCard : ScenarioBase
{
    protected override string ScenarioName => "S140-earlier-computer-on-the-card";

    [AvaloniaFact] public async Task Run_S140() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var dest = new Destination { Name = "Google Drive", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("repo") };
        var oldDocs = Path.Combine(ctx.RootDir, "old-account", "Documents");
        var newDocs = ctx.MakeSource("Documents", targetBytes: 4096);
        var photos = ctx.MakeSource("Photos", targetBytes: 4096);
        var backup = new Backup { Name = "local_docs", SourcePaths = { oldDocs, photos }, LastSuccessUtc = DateTime.UtcNow.AddDays(-1),
            LastRunStatus = BackupRunStatus.Success, LastRunEndUtc = DateTime.UtcNow.AddDays(-1) };
        backup.SourceLastSizeBytes[oldDocs] = 31_400_000_000;
        backup.SourceLastSizeBytes[photos] = 16_800_000_000;
        backup.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(dest); cfg.Backups.Add(backup); });
        ServiceLocator.Logs.AppendRun(new RunRecord { BackupId = backup.Id, BackupName = backup.Name, StartedUtc = DateTime.UtcNow.AddDays(-1).AddMinutes(-5),
            EndedUtc = DateTime.UtcNow.AddDays(-1), Status = BackupRunStatus.Success, Summary = "Completed" });

        // Make this my computer, Documents replaced by this account's.
        var decisions = new[] { new SourceRemap.Decision(new SourceRemap.Move(backup.Id, backup.Name, oldDocs, newDocs), SourceRemap.Choice.UseFound) };
        OtherComputerFlow.TakeOver("STUDY-PC", decisions);
        var saved = ServiceLocator.Config.Current.Backups.Single(b => b.Id == backup.Id);
        var entry = Assert.Single(saved.EarlierComputers);
        Assert.Equal(new[] { newDocs, photos }, saved.SourcePaths);
        Assert.InRange(entry.KeepUntilUtc, DateTime.UtcNow.AddMonths(6).AddMinutes(-5), DateTime.UtcNow.AddMonths(6));

        var notices = new List<(string Title, string Detail)>();
        ServiceLocator.Notifier.NotificationObserved = (title, detail, _, _, _) => { lock (notices) notices.Add((title, detail)); };
        try
        {
            using var main = new MainWindowViewModel();
            // A closed window's state goes a little later: the notification
            // comes once from both (GitHub's Linux machine, 22 December 2026).
            using var closed = new MainWindowViewModel();
            var host = ctx.Driver.Show(new MainWindow { Width = 1100, Height = 760, DataContext = main });
            await ctx.Driver.PumpAsync(300);
            var card = main.Backups.Cards.Single();
            var view = host.GetVisualDescendants().OfType<BackupCard>().Single();
            Grid Line() => view.GetVisualDescendants().OfType<Grid>().Single(g => g.Name == "EarlierComputerLine");
            Assert.True(card.HasEarlierComputer);
            Assert.True(Line().IsEffectivelyVisible);
            var date = EarlierComputers.Date(entry.KeepUntilUtc);
            Assert.Equal($"STUDY-PC's last backup is kept until {date} · about {HumanFormat.Size(48_200_000_000)} of files. With it, its backups of 1 folder not on this computer, in Restore files.",
                card.EarlierComputerLine);
            Assert.False(card.EarlierComputerEndsSoon);
            Assert.Empty(notices);
            ctx.Snapshot(host, "card says until when",
                $"local_docs' card, under its buttons: \"{card.EarlierComputerLine}\" with Keep longer and Stop keeping it.");

            // Keep longer: 6 more months.
            Assert.True(ctx.Driver.ClickButton(Line(), "Keep longer"));
            // Saved off the window's thread: a busy computer takes longer.
            for (var n = 0; n < 500 && ServiceLocator.Config.Current.Backups.Single(b => b.Id == backup.Id).EarlierComputers.Single().KeepUntilUtc == entry.KeepUntilUtc; n++) await ctx.Driver.PumpAsync(20);
            await ctx.Driver.PumpAsync(300);
            var longer = ServiceLocator.Config.Current.Backups.Single(b => b.Id == backup.Id).EarlierComputers.Single().KeepUntilUtc;
            Assert.Equal(entry.KeepUntilUtc.AddMonths(6), longer);
            Assert.Contains(EarlierComputers.Date(longer), main.Backups.Cards.Single().EarlierComputerLine);

            // Two weeks before the end: the card says what happens then, and a notification once.
            ServiceLocator.Config.Update(c => c.Backups.Single(b => b.Id == backup.Id).EarlierComputers.Single().KeepUntilUtc = DateTime.UtcNow.AddDays(10));
            main.Backups.Refresh();
            await ctx.Driver.PumpAsync(300);
            card = main.Backups.Cards.Single();
            Assert.True(card.EarlierComputerEndsSoon);
            // Sent off the window's thread: a busy computer takes longer.
            for (var n = 0; n < 500; n++)
            {
                lock (notices) if (notices.Count > 0) break;
                await ctx.Driver.PumpAsync(20);
            }
            await ctx.Driver.PumpAsync(100);
            var (title, detail) = Assert.Single(notices);
            Assert.Equal($"«local_docs»: STUDY-PC's last backup is kept until {EarlierComputers.Date(DateTime.UtcNow.AddDays(10))}", title);
            Assert.StartsWith(card.EarlierComputerTooltip, detail);
            Assert.EndsWith("Take what you need from it in Restore files, or choose Keep longer on the backup's card.", detail);
            // Its Documents is this computer's Documents' history: nothing is said to go with it.
            Assert.Contains("goes under this backup's keep settings, like every other backup.", card.EarlierComputerTooltip);
            Assert.DoesNotContain("removed", card.EarlierComputerTooltip);
            main.Backups.Refresh();
            await ctx.Driver.PumpAsync(200);
            Assert.Single(notices); // once
            ctx.Snapshot(host, "ends soon",
                $"Ten days before the end the line turns amber: \"{card.EarlierComputerTooltip}\". A notification said it once.");

            // Restore files lists today's folders: STUDY-PC's Documents is in this account's own revisions.
            var restore = main.Restore;
            main.SelectedNav = NavItem.Restore;
            await ctx.Driver.PumpAsync(300);
            restore.SelectedBackup = ServiceLocator.Config.Current.Backups.Single(b => b.Id == backup.Id);
            await restore.NextFromBackupCommand.ExecuteAsync(null);
            await ctx.Driver.PumpAsync(300);
            Assert.True(restore.IsStepPickSource);
            Assert.Equal(new[] { (newDocs, true, (string?)null), (photos, true, null) },
                restore.SourcesForBackup.Select(r => (r.Path, r.IsSelected, r.Note)));
            Assert.Equal(newDocs, EarlierComputers.OriginalPlace(restore.SelectedBackup!, oldDocs, DateTime.UtcNow));
            ctx.Snapshot(host, "restore lists todays folders",
                "Restore files, Which folders do you want to restore?: this computer's Documents and Photos, both ticked. STUDY-PC's Documents is not listed apart: its revisions are in this Documents' own list.");

            // Stop keeping it: asked first, then the line goes.
            main.SelectedNav = NavItem.Backups;
            await ctx.Driver.PumpAsync(300);
            var asked = 0;
            BackupsViewModel.StopKeepingConfirmOverride = () => { asked++; return Task.FromResult(false); };
            await main.Backups.StopKeepingEarlierComputerCommand.ExecuteAsync(main.Backups.Cards.Single());
            Assert.Equal(1, asked);
            Assert.Single(ServiceLocator.Config.Current.Backups.Single(b => b.Id == backup.Id).EarlierComputers); // Keep it
            BackupsViewModel.StopKeepingConfirmOverride = () => { asked++; return Task.FromResult(true); };
            await main.Backups.StopKeepingEarlierComputerCommand.ExecuteAsync(main.Backups.Cards.Single());
            await ctx.Driver.PumpAsync(300);
            Assert.Equal(2, asked);
            // The record stays: its Documents is still this Documents' history, no longer kept apart.
            var stopped = ServiceLocator.Config.Current.Backups.Single(b => b.Id == backup.Id);
            Assert.True(Assert.Single(stopped.EarlierComputers).KeepUntilUtc <= DateTime.UtcNow);
            Assert.Equal(new[] { oldDocs }, EarlierComputers.HistoryOf(stopped, newDocs, DateTime.UtcNow));
            Assert.False(main.Backups.Cards.Single().HasEarlierComputer);
            Assert.False(host.GetVisualDescendants().OfType<BackupCard>().Single().GetVisualDescendants().OfType<Grid>().Single(g => g.Name == "EarlierComputerLine").IsVisible);
        }
        finally
        {
            ServiceLocator.Notifier.NotificationObserved = null;
            BackupsViewModel.StopKeepingConfirmOverride = null;
            // Later tests may share this settings folder: no computer named.
            File.Delete(ComputerClaim.PathOf());
        }
    }
}
