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
            Environment.SetEnvironmentVariable(ComputerClaim.TestVariable, "5f1c0b6e-old-laptop|ERWIN-PC");
            Assert.Null(ComputerClaim.ClaimIfUnclaimed());
            // The same folder on the new laptop.
            Environment.SetEnvironmentVariable(ComputerClaim.TestVariable, "9a77d2c4-new-laptop|CAMILLE-LAPTOP");
            Assert.Equal("ERWIN-PC", ComputerClaim.ClaimIfUnclaimed());

            var owner = ctx.Driver.Show(new Window { Width = 400, Height = 300 });
            var window = new OtherComputerWindow("ERWIN-PC", []);
            var answer = window.AskAsync(owner);
            await ctx.Driver.PumpAsync(300);
            ctx.Snapshot(window, "the question",
                "\"This isn't the computer that backs up\", \"Backspace backs up from ERWIN-PC. Your backups are safe.\", then two large choices: Get my files back, and Make this my computer.");
            Assert.True(ctx.Driver.ClickButton(window, "Get my files back"));
            await ctx.Driver.PumpAsync(100);
            Assert.Equal(OtherComputerWindow.Choice.RestoreOnly, await answer);

            // The account has another name on the new laptop: its Documents is offered.
            var docs = new AppConfig();
            docs.Backups.Add(new Backup { Name = "local_docs", SourcePaths = { @"C:\Users\erwin\Documents", @"D:\Photos" } });
            var moves = SourceRemap.Suggest(docs, @"C:\Users\camille", p => p is @"C:\Users\camille\Documents");
            window = new OtherComputerWindow("ERWIN-PC", moves);
            answer = window.AskAsync(owner);
            await ctx.Driver.PumpAsync(200);
            Assert.True(ctx.Driver.ClickButton(window, "Make this my computer"));
            await ctx.Driver.PumpAsync(300);
            ctx.Snapshot(window, "same folders here",
                "\"Use the same folders here?\": C:\\Users\\camille\\Documents (local_docs, instead of C:\\Users\\erwin\\Documents) and D:\\Photos (not on this computer), then Back, Keep them as they are, Use these folders.");
            Assert.True(ctx.Driver.ClickButton(window, "Use these folders"));
            await ctx.Driver.PumpAsync(100);
            Assert.Equal(OtherComputerWindow.Choice.TakeOver, await answer);
            Assert.True(window.UseFoldersFound);
            owner.Close();

            // Restore only: Backups says so; nothing runs from here.
            using var main = new MainWindowViewModel();
            var host = ctx.Driver.Show(new MainWindow { Width = 1100, Height = 700, DataContext = main });
            await ctx.Driver.PumpAsync(400);
            Assert.True(main.Backups.IsRestoreOnly);
            Assert.Equal("ERWIN-PC backs up from these settings.", main.Backups.RestoreOnlyDetail);
            Assert.True(host.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "RestoreOnlyNotice").IsEffectivelyVisible);
            var record = await ServiceLocator.Orchestrator.RunBackupAsync(ServiceLocator.Config.Current.Backups.Single(), default);
            Assert.Equal(BackupRunStatus.Skipped, record.Status);
            Assert.Equal(BackupCardViewModel.RestoreOnlyLabel, main.Backups.Cards.Single().NextRunLabel);
            ctx.Snapshot(host, "restore only banner",
                "Backups with an amber strip: \"Restore only on this computer  ERWIN-PC backs up from these settings.\" and a Make this my computer button; the card reads \"Next: none, this computer only restores\".");

            // Make this my computer: the banner goes, backups run from here.
            OtherComputerFlow.TakeOver("ERWIN-PC", []);
            await ctx.Driver.PumpAsync(300);
            Assert.False(main.Backups.IsRestoreOnly);
            Assert.EndsWith("(Daily)", main.Backups.Cards.Single().NextRunLabel);
            Assert.False(host.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "RestoreOnlyNotice").IsEffectivelyVisible);

            // The old laptop, if it comes back, only restores.
            Environment.SetEnvironmentVariable(ComputerClaim.TestVariable, "5f1c0b6e-old-laptop|ERWIN-PC");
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
