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

/// <summary>
/// U306 (owner go-ahead, 4 December 2026): the Backspace folder, synced,
/// opened on a new laptop. Backspace asks first: get files back (restore
/// only) or make this the computer that backs up; missing folders are
/// offered in this account. While it only restores, Backups says so and
/// nothing runs from there.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S124_OtherComputer : ScenarioBase
{
    protected override string ScenarioName => "S124-other-computer";

    [AvaloniaFact] public async Task Run_S124() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var previous = Environment.GetEnvironmentVariable(ComputerClaim.TestVariable);
        try
        {
            var dest = new Destination { Name = "Google Drive", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("repo") };
            var backup = new Backup { Name = "local_c", SourcePaths = { ctx.MakeSource("c", targetBytes: 20_000) } };
            backup.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });
            ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(dest); cfg.Backups.Add(backup); });

            // The old laptop backed up from this folder.
            Environment.SetEnvironmentVariable(ComputerClaim.TestVariable, "5f1c0b6e-old-laptop|STUDY-PC");
            Assert.Null(ComputerClaim.ClaimIfUnclaimed());
            // The same folder on the new laptop.
            Environment.SetEnvironmentVariable(ComputerClaim.TestVariable, "9a77d2c4-new-laptop|CAMILLE-LAPTOP");
            Assert.Equal("STUDY-PC", ComputerClaim.ClaimIfUnclaimed());

            var owner = ctx.Driver.Show(new Window { Width = 400, Height = 300 });
            var window = new OtherComputerWindow("STUDY-PC", []);
            var answer = window.AskAsync(owner);
            await ctx.Driver.PumpAsync(300);
            ctx.Snapshot(window, "the question",
                "\"Backspace was set up on STUDY-PC\", \"Your backups are safe. Choose what this computer does with them: a reinstalled system counts as another computer.\", when it last backed up, then two large choices: Get my files back, and Make this my computer.");
            Assert.True(ctx.Driver.ClickButton(window, "Get my files back"));
            await ctx.Driver.PumpAsync(100);
            Assert.Equal(OtherComputerWindow.Choice.RestoreOnly, await answer);

            // The account has another name on the new laptop: its Documents is offered.
            var docs = new AppConfig();
            docs.Backups.Add(new Backup { Name = "local_docs", SourcePaths = { @"C:\Users\chris\Documents", @"D:\Photos" } });
            var moves = SourceRemap.Suggest(docs, @"C:\Users\camille", p => p is @"C:\Users\camille\Documents");
            window = new OtherComputerWindow("STUDY-PC", moves, docs);
            answer = window.AskAsync(owner);
            await ctx.Driver.PumpAsync(200);
            Assert.True(ctx.Driver.ClickButton(window, "Make this my computer"));
            await ctx.Driver.PumpAsync(300);
            // Folder by folder (owner, 5 December 2026), the suggestion ticked.
            RadioButton Radio(int card, string label) => window.GetVisualDescendants().OfType<Border>()
                .Where(b => b.Child is StackPanel s && s.Children.Count == 3).ElementAt(card)
                .GetVisualDescendants().OfType<RadioButton>().Single(r => r.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == label));
            Assert.True(Radio(0, @"Back up C:\Users\camille\Documents instead").IsChecked);
            Assert.False(Radio(0, "Keep it in the backup").IsChecked);
            Assert.True(Radio(1, "Keep it in the backup").IsChecked);
            Assert.Empty(window.GetVisualDescendants().OfType<RadioButton>().Where(r => r.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text.StartsWith("Back up D:"))));
            ctx.Snapshot(window, "same folders here",
                "\"Some folders aren't on this computer\", \"Choose what each backup does with them.\" A card for C:\\Users\\chris\\Documents (in «local_docs», not on this computer) with three choices, Back up C:\\Users\\camille\\Documents instead ticked; a card for D:\\Photos (a drive that isn't connected, perhaps) with Keep it in the backup ticked and Stop backing it up; then Back and Make this my computer.");

            // Stopping both would leave the backup with nothing: refused, said in red.
            Radio(0, "Stop backing it up").IsChecked = true;
            Radio(1, "Stop backing it up").IsChecked = true;
            Assert.True(ctx.Driver.ClickButton(window, "Make this my computer"));
            await ctx.Driver.PumpAsync(200);
            Assert.False(answer.IsCompleted);
            var emptied = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "EmptiedBackup");
            Assert.True(emptied.IsVisible);
            Assert.Equal("«local_docs» would have no folder left. Keep one of its folders, or remove the backup later in Backups.", emptied.Text);
            ctx.Snapshot(window, "a backup left with no folder",
                "Both folders set to Stop backing it up: a red line \"«local_docs» would have no folder left. Keep one of its folders, or remove the backup later in Backups.\" above the buttons; the window stays open.");

            Radio(0, @"Back up C:\Users\camille\Documents instead").IsChecked = true;
            Assert.True(ctx.Driver.ClickButton(window, "Make this my computer"));
            await ctx.Driver.PumpAsync(100);
            Assert.Equal(OtherComputerWindow.Choice.TakeOver, await answer);
            Assert.Equal([SourceRemap.Choice.UseFound, SourceRemap.Choice.Stop], window.Decisions.Select(d => d.Choice));
            SourceRemap.Apply(docs, window.Decisions);
            Assert.Equal([@"C:\Users\camille\Documents"], docs.Backups.Single().SourcePaths);
            owner.Close();

            // Restore only: Backups says so; nothing runs from here.
            using var main = new MainWindowViewModel();
            var host = ctx.Driver.Show(new MainWindow { Width = 1100, Height = 700, DataContext = main });
            await ctx.Driver.PumpAsync(400);
            Assert.True(main.Backups.IsRestoreOnly);
            Assert.Equal("STUDY-PC backs up from these settings.", main.Backups.RestoreOnlyDetail);
            Assert.True(host.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "RestoreOnlyNotice").IsEffectivelyVisible);
            var record = await ServiceLocator.Orchestrator.RunBackupAsync(ServiceLocator.Config.Current.Backups.Single(), default);
            Assert.Equal(BackupRunStatus.Skipped, record.Status);
            Assert.Equal(BackupCardViewModel.RestoreOnlyLabel, main.Backups.Cards.Single().NextRunLabel);
            ctx.Snapshot(host, "restore only banner",
                "Backups with an amber strip: \"Restore only on this computer  STUDY-PC backs up from these settings.\" and a Make this my computer button; the card reads \"Next: none, this computer only restores\".");

            // Nor does Destinations erase or prune what STUDY-PC stored (U463).
            DestinationsViewModel.OwnerForTests = () => host;
            try
            {
                main.SelectedNav = NavItem.Destinations;
                await ctx.Driver.PumpAsync(300);
                var row = main.Destinations.Rows.Single();
                foreach (var command in new System.Windows.Input.ICommand[] { main.Destinations.DeleteCommand, main.Destinations.PruneCommand })
                {
                    command.Execute(row);
                    await ctx.Driver.PumpAsync(300);
                    var refused = Assert.IsType<DestructiveConfirmWindow>(Assert.Single(host.OwnedWindows));
                    Assert.Contains(refused.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "This computer only restores");
                    if (command == main.Destinations.DeleteCommand)
                        ctx.Snapshot(refused, "removing a destination is refused",
                            "\"This computer only restores\", \"STUDY-PC backs up from these settings. To back up from here instead, choose Make this my computer at the top of Backups.\" and one button: nothing is erased.");
                    refused.Close();
                    await ctx.Driver.PumpAsync(100);
                }
                Assert.Single(ServiceLocator.Config.Current.Destinations);
            }
            finally { DestinationsViewModel.OwnerForTests = null; }
            main.SelectedNav = NavItem.Backups;
            await ctx.Driver.PumpAsync(300);

            // Make this my computer: the banner goes, backups run from here.
            OtherComputerFlow.TakeOver("STUDY-PC", []);
            await ctx.Driver.PumpAsync(300);
            Assert.False(main.Backups.IsRestoreOnly);
            Assert.EndsWith("(Daily)", main.Backups.Cards.Single().NextRunLabel);
            Assert.False(host.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "RestoreOnlyNotice").IsEffectivelyVisible);

            // The old laptop, if it comes back, only restores.
            Environment.SetEnvironmentVariable(ComputerClaim.TestVariable, "5f1c0b6e-old-laptop|STUDY-PC");
            Assert.Equal("CAMILLE-LAPTOP", ComputerClaim.OtherComputer());
        }
        finally
        {
            Environment.SetEnvironmentVariable(ComputerClaim.TestVariable, previous);
            // Later tests may share this settings folder: no computer named.
            System.IO.File.Delete(ComputerClaim.PathOf());
        }
    }
}
