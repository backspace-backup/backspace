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
/// U304 (owner go-ahead, 4 December 2026): each backup card's More menu has
/// Move up and Move down. Backups shows that order, the Restore list follows
/// it, and backups waiting for the same destination start in it (U303).
/// Until a backup is moved, the order is alphabetical, as before.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S122_ReorderBackups : ScenarioBase
{
    protected override string ScenarioName => "S122-reorder-backups";

    [AvaloniaFact] public async Task Run_S122() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var dest = new Destination { Name = "Google Drive", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("repo") };
        // Added in a different order than their names: the list starts alphabetical.
        var names = new[] { "local_dropbox", "local_d", "local_c" };
        var backups = names.Select(n => new Backup { Name = n, SourcePaths = { ctx.MakeSource(n, targetBytes: 20_000) } }).ToList();
        foreach (var b in backups) b.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(dest); cfg.Backups.AddRange(backups); });

        using var main = new MainWindowViewModel();
        var host = ctx.Driver.Show(new MainWindow { Width = 1100, Height = 900, DataContext = main });
        await ctx.Driver.PumpAsync(300);
        string[] Shown() => main.Backups.Cards.Select(c => c.Snapshot.Name).ToArray();
        Assert.Equal(["local_c", "local_d", "local_dropbox"], Shown());

        MenuFlyout OpenMore(string name)
        {
            var card = host.GetVisualDescendants().OfType<BackupCard>().Single(c => (c.DataContext as BackupCardViewModel)?.Snapshot.Name == name);
            var more = card.GetVisualDescendants().OfType<Button>().Single(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "More"));
            more.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            return (MenuFlyout)more.Flyout!;
        }
        MenuItem Item(MenuFlyout menu, string header) => menu.Items.OfType<MenuItem>().Single(i => (i.Header as string) == header);

        // The first card can't go up, the last can't go down.
        var first = OpenMore("local_c");
        await ctx.Driver.PumpAsync(100);
        Assert.False(Item(first, "Move up").IsEnabled);
        Assert.True(Item(first, "Move down").IsEnabled);
        first.Hide();
        var last = OpenMore("local_dropbox");
        await ctx.Driver.PumpAsync(100);
        Assert.True(Item(last, "Move up").IsEnabled);
        Assert.False(Item(last, "Move down").IsEnabled);
        last.Hide();

        // local_dropbox up twice: it becomes first.
        for (var i = 0; i < 2; i++)
        {
            var menu = OpenMore("local_dropbox");
            await ctx.Driver.PumpAsync(100);
            var up = Item(menu, "Move up");
            up.Command!.Execute(up.CommandParameter);
            menu.Hide();
            await ctx.Driver.PumpAsync(200);
        }
        Assert.Equal(["local_dropbox", "local_c", "local_d"], Shown());
        var saved = ServiceLocator.Config.Current;
        Assert.True(saved.BackupsInSavedOrder);
        Assert.Equal(["local_dropbox", "local_c", "local_d"], BackupOrder.Of(saved).Select(b => b.Name));
        Assert.Equal(0, BackupOrder.RankOf(saved, backups[0].Id));
        ctx.Snapshot(host, "moved to the top",
            "Backups lists local_dropbox first, then local_c and local_d: local_dropbox was moved up twice with More > Move up.");

        // A rename keeps the place; Restore lists backups in the same order.
        ServiceLocator.Config.Update(cfg => cfg.Backups.Single(b => b.Id == backups[1].Id).Name = "a_renamed_d");
        await ctx.Driver.PumpAsync(300);
        Assert.Equal(["local_dropbox", "local_c", "a_renamed_d"], Shown());
        Assert.Equal(["local_dropbox", "local_c", "a_renamed_d"], BackupOrder.Of(ServiceLocator.Config.Current).Select(b => b.Name));
        main.Restore.Refresh();
        Assert.Equal(["local_dropbox", "local_c", "a_renamed_d"], main.Restore.Backups.Select(b => b.Name));
        // Tests that run next expect alphabetical order.
        ServiceLocator.Config.Update(cfg => cfg.BackupsInSavedOrder = false);
    }
}
