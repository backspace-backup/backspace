using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// U292 (owner, 2 December 2026): "user should at least be prompted to erase
/// the data as that's what most people would want. Show me the UX flow for
/// each such case (removing backup, removing destination)."
/// <list type="number">
/// <item>Removing a backup (its card's Remove): every copy it stored is erased, after typing OK.</item>
/// <item>Removing a destination (Destinations page): what its backups stored there is erased, after typing OK.</item>
/// <item>Removing a destination from one backup (backup editor): asked whether to erase what the
/// backup stored there (then typing OK) or keep it.</item>
/// </list>
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S119_RemovingAsksAboutStoredData : ScenarioBase
{
    protected override string ScenarioName => "S119-removing-asks-about-stored-data";

    [AvaloniaFact] public async Task Run_S119() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var drive = new Destination { Name = "Google Drive - backups", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("drive") };
        var passport = new Destination { Name = "My Passport", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("passport") };
        var localC = new Backup { Name = "local_c", SourcePaths = { ctx.MakeSource("c", targetBytes: 2048) },
            Targets = { new BackupTarget { DestinationId = drive.Id, StorageName = "default" }, new BackupTarget { DestinationId = passport.Id, StorageName = "default" } } };
        var localD = new Backup { Name = "local_d", SourcePaths = { ctx.MakeSource("d", targetBytes: 2048) },
            Targets = { new BackupTarget { DestinationId = drive.Id, StorageName = "default" } } };
        ServiceLocator.Config.Update(c => { c.Destinations.Add(drive); c.Destinations.Add(passport); c.Backups.Add(localC); c.Backups.Add(localD); });
        var owner = ctx.Driver.Show(new Window { Width = 1000, Height = 700 });

        // 1. Removing a backup.
        var removeBackup = BackupsViewModel.RemovalConfirmation(localC).ShowDialog<bool>(owner);
        ctx.Driver.Pump();
        var dialog = owner.OwnedWindows.OfType<DestructiveConfirmWindow>().Single();
        Assert.Contains("every copy it stored at «Google Drive - backups», «My Passport» is deleted", dialog.FindControl<TextBlock>("SubtitleBlock")!.Text);
        ctx.Snapshot(dialog, "1-remove-backup", "Backups page, a card's Remove: «Remove local_c?» says every copy it stored at both destinations is deleted; type OK to confirm, or Cancel.");
        Assert.True(ctx.Driver.ClickButton(dialog, "Cancel")); ctx.Driver.Pump();
        Assert.False(await removeBackup);

        // 2. Removing a destination.
        var removeDestination = DestinationsViewModel.DeletionConfirmation(drive, ServiceLocator.Config.Current.Backups).ShowDialog<bool>(owner);
        ctx.Driver.Pump();
        dialog = owner.OwnedWindows.OfType<DestructiveConfirmWindow>().Single();
        var text = dialog.FindControl<TextBlock>("SubtitleBlock")!.Text!;
        Assert.Contains("snapshots belonging to its configured backups will be erased", text);
        Assert.Contains("local_d", text);
        ctx.Snapshot(dialog, "2-remove-destination", "Destinations page, Remove: «Remove this destination and its data?» says its backups' snapshots there are erased (other files stay), names local_c (keeps My Passport) and local_d (left with no destination); type OK to confirm.");
        Assert.True(ctx.Driver.ClickButton(dialog, "Cancel")); ctx.Driver.Pump();
        Assert.False(await removeDestination);

        // 3. Removing a destination from one backup, in its editor.
        using var editor = new BackupEditorViewModel(localC, isNew: false);
        var row = editor.Targets.Single(t => t.DestinationId == passport.Id);
        // The real question, as the editor builds it, shown for the picture.
        var choiceTask = editor.RemoveTargetCommand.ExecuteAsync(row);
        ctx.Driver.Pump();
        var choice = DriveChoiceWindow.Asking;
        Assert.NotNull(choice);
        var body = choice!.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Contains("Remove «My Passport» from «local_c»?", body);
        ctx.Snapshot(choice, "3-remove-destination-from-backup", "Backup editor, the trash button on My Passport: «Remove My Passport from local_c?» with Not now, Keep them there, and Erase its backups there… (red), which then asks to type OK.");
        Assert.True(ctx.Driver.ClickButton(choice, "Not now")); ctx.Driver.Pump();
        await choiceTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(editor.Targets, t => t.DestinationId == passport.Id); // Not now: nothing changes

        // Keep them there: removed from the backup only.
        editor.RemoveTargetChoiceOverride = _ => Task.FromResult(DriveChoiceWindow.Choice.Decline);
        await editor.RemoveTargetCommand.ExecuteAsync(row);
        Assert.DoesNotContain(editor.Targets, t => t.DestinationId == passport.Id);
        // A destination added in this editor and not saved: removed without asking.
        editor.RemoveTargetChoiceOverride = _ => throw new InvalidOperationException("Nothing was stored there yet: no question.");
        editor.Targets.Add(new TargetRow(passport, "new storage", null));
        await editor.RemoveTargetCommand.ExecuteAsync(editor.Targets.Last());
        Assert.DoesNotContain(editor.Targets, t => t.StorageName == "new storage");
        owner.Close();
    }
}
