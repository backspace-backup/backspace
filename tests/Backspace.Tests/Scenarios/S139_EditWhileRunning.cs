using System;
using System.Linq;
using System.Threading;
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

/// <summary>
/// U360, U361, U362 (owner, 10 December 2026): "not grey out the More button
/// while a backup or check is running. Only grey out the Remove Backup...
/// entry. And in Edit backup settings, it should be possible to at least see
/// the current settings ... What if a user edits a backup and then suddenly in
/// the background it starts running?"
///
/// While the backup runs (here, as the background service would run it: a run
/// holding the backup in another process), More opens and Edit backup settings
/// shows the settings read-only, says why, offers Stop, and unlocks by itself
/// once the run has really ended. With the settings open, a backup that becomes
/// due waits, the window says so, and after Save it runs with the saved settings.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S139_EditWhileRunning : ScenarioBase
{
    protected override string ScenarioName => "S139-edit-while-running";

    [AvaloniaFact] public async Task Run_S139() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var dest = new Destination { Name = "NAS", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("nas") };
        var backup = new Backup { Name = "FTP", SourcePaths = { ctx.MakeSource("ftp", targetBytes: 8_000) },
            LastRunStatus = BackupRunStatus.Success, LastRunEndUtc = DateTime.UtcNow.AddHours(-1) };
        backup.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(dest); cfg.Backups.Add(backup); });

        using var mainVm = new MainWindowViewModel();
        var main = ctx.Driver.Show(new MainWindow { DataContext = mainVm, Width = 1180, Height = 900 });
        mainVm.Backups.TestRestoreOwner = () => main;
        await ctx.Driver.PumpAsync(300);
        var cardView = main.GetVisualDescendants().OfType<BackupCard>().Single();
        var card = (BackupCardViewModel)cardView.DataContext!;

        // ---- 1. Running: More opens, the settings show read-only ----
        var run = await BackupSettingsGuard.UseAsync(backup.Id, null, CancellationToken.None);
        card.SetRunning(DateTime.UtcNow.AddMinutes(-2));
        ctx.Driver.Pump();
        var more = cardView.FindControl<Button>("MoreActionsButton")!;
        Assert.True(more.IsEffectivelyEnabled);
        ClickControl(ctx, main, more);
        var menu = Assert.IsType<MenuFlyout>(more.Flyout);
        Assert.True(menu.IsOpen);
        var items = menu.Items.OfType<MenuItem>().ToArray();
        Assert.False(items.Single(i => Equals(i.Header, "Remove backup…")).IsEnabled);
        var edit = items.Single(i => Equals(i.Header, "Edit backup settings"));
        Assert.True(edit.IsEnabled);
        var popup = TopLevel.GetTopLevel(edit)!;
        var at = edit.TranslatePoint(new Point(edit.Bounds.Width / 2, edit.Bounds.Height / 2), popup)!.Value;
        popup.MouseDown(at, MouseButton.Left); popup.MouseUp(at, MouseButton.Left);
        ctx.Driver.Pump();

        var editor = await EditorAsync(ctx, main);
        editor.Width = 1040; editor.Height = 860;
        var vm = (BackupEditorViewModel)editor.DataContext!;
        await ctx.Driver.PumpAsync(200);
        Assert.True(vm.IsViewOnly);
        Assert.Equal("Settings of FTP", vm.Header.Text);
        Assert.Equal("FTP", vm.Header.Name);
        Assert.True(editor.FindControl<Border>("ViewOnlyBanner")!.IsEffectivelyVisible);
        Assert.Equal(BackupEditorViewModel.RunningMessage, editor.FindControl<TextBlock>("ViewOnlyText")!.Text);
        Assert.True(editor.FindControl<Button>("StopRunButton")!.IsEffectivelyVisible);
        Assert.False(editor.FindControl<Button>("SaveButton")!.IsEffectivelyVisible);
        Assert.False(editor.FindControl<Button>("SaveAndRunButton")!.IsEffectivelyVisible);
        Assert.Equal("Close", editor.FindControl<Button>("CancelButton")!.Content);
        var overview = editor.FindControl<StackPanel>("OverviewContent")!;
        Assert.False(overview.IsEffectivelyEnabled);
        var nameBox = overview.GetVisualDescendants().OfType<TextBox>().First();
        Assert.Equal("FTP", nameBox.Text);
        Assert.False(nameBox.IsEffectivelyEnabled);
        // A real click on the name changes nothing.
        var nameAt = nameBox.TranslatePoint(new Point(10, nameBox.Bounds.Height / 2), editor)!.Value;
        editor.MouseDown(nameAt, MouseButton.Left); editor.MouseUp(nameAt, MouseButton.Left);
        editor.KeyTextInput("X");
        ctx.Driver.Pump();
        Assert.Equal("FTP", vm.Name);
        Assert.True(editor.FindControl<TextBox>("RulesEditor")!.IsReadOnly);
        // Another window can't take the settings either.
        using (var other = new BackupEditSession(backup.Id)) Assert.Equal(EditBlock.Running, other.TryTake());
        ctx.Snapshot(editor, "01-read-only-while-running",
            "Settings of FTP, the name in a pill: an amber line says the backup is running so its settings are shown read-only, to stop it or keep the window open (it unlocks by itself), with Stop the run; the settings show greyed out, the footer has only Close.");

        // Stop: the window says it is stopping and waits for the run to end.
        ClickControl(ctx, editor, editor.FindControl<Button>("StopRunButton")!);
        await ctx.Driver.PumpAsync(100);
        Assert.True(vm.Stopping);
        Assert.StartsWith("Stopping the run…", vm.ViewOnlyMessage);
        Assert.False(editor.FindControl<Button>("StopRunButton")!.IsEffectivelyVisible);
        Assert.True(vm.IsViewOnly);

        // ---- 2. The run ends: the window unlocks by itself ----
        run.Dispose();
        card.SetRun(CardRun.None);
        for (var n = 0; n < 150 && vm.IsViewOnly; n++) await ctx.Driver.PumpAsync(20);
        Assert.False(vm.IsViewOnly);
        Assert.Equal("Edit FTP", vm.Header.Text);
        // U437: the name is in a pill, not in quotes.
        var pill = editor.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "NamePill");
        Assert.True(pill.IsEffectivelyVisible);
        var pillText = Assert.IsType<TextBlock>(pill.Child);
        Assert.Equal("FTP", pillText.Text);
        // The name stands on the same line of text as "Edit" (22 December 2026).
        var editWord = editor.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "Before" && t.Text == "Edit");
        double Line(TextBlock text) => text.TranslatePoint(new Avalonia.Point(0, text.TextLayout.Baseline), editor)!.Value.Y;
        Assert.InRange(Line(pillText) - Line(editWord), -0.6, 0.6);
        Assert.True(overview.IsEffectivelyEnabled);
        Assert.True(editor.FindControl<Button>("SaveButton")!.IsEffectivelyVisible);
        Assert.True(editor.FindControl<Border>("UnlockedBanner")!.IsEffectivelyVisible);
        Assert.False(editor.FindControl<TextBox>("RulesEditor")!.IsReadOnly);
        Assert.True(editor.FindControl<Button>("ChangeSources")!.IsEffectivelyEnabled);
        await ctx.Driver.PumpAsync(500); // the buttons' colors fade back in
        ctx.Snapshot(editor, "02-unlocked-after-the-run",
            "Edit FTP, the name in a pill: the run has ended, a green line says the settings can change now; the settings are no longer greyed out and Save & Run and Save are back.");

        // ---- 3. Settings open: a backup that becomes due waits ----
        var due = ServiceLocator.Config.Current.Backups.Single(b => b.Id == backup.Id);
        var started = Task.Run(() => ServiceLocator.Orchestrator.RunBackupAsync(due, CancellationToken.None, automatic: true));
        for (var n = 0; n < 150 && !vm.HasRunWaiting; n++) await ctx.Driver.PumpAsync(20);
        Assert.True(vm.HasRunWaiting);
        Assert.False(started.IsCompleted);
        Assert.False(ServiceLocator.Orchestrator.IsRunning(backup.Id));
        Assert.Equal("«FTP» is due to run and waits until you save or close this window.", editor.FindControl<TextBlock>("RunWaitingText")!.Text);
        Assert.True(editor.FindControl<Border>("RunWaitingBanner")!.IsEffectivelyVisible);
        ctx.Snapshot(editor, "03-a-due-backup-waits-for-the-window",
            "Edit «FTP» with the settings open: an amber line says «FTP» is due to run and waits until you save or close this window. Nothing runs meanwhile.");

        // Change the name and Save: the run then starts, with the saved settings.
        vm.Name = "FTP uploads";
        var saved = DateTime.UtcNow;
        Click(ctx, editor, "Save");
        for (var n = 0; n < 200 && main.OwnedWindows.OfType<BackupEditorWindow>().Any(); n++) await ctx.Driver.PumpAsync(20);
        Assert.Empty(main.OwnedWindows.OfType<BackupEditorWindow>());
        var record = await started.WaitAsync(TimeSpan.FromMinutes(2));
        Assert.True(record.Status is BackupRunStatus.Success or BackupRunStatus.Warning, record.Summary);
        Assert.Equal("FTP uploads", record.BackupName);
        Assert.True(record.StartedUtc >= saved.AddSeconds(-1), $"The run started at {record.StartedUtc:O}, before Save at {saved:O}.");
        ctx.Report.RecordNote("due backup after Save",
            $"Started {record.StartedUtc:HH:mm:ss.fff}, after Save at {saved:HH:mm:ss.fff}, as «{record.BackupName}»: {record.Status}.");
        main.Close();
    }

    private static async Task<BackupEditorWindow> EditorAsync(ScenarioContext ctx, Window main)
    {
        BackupEditorWindow? editor = null;
        for (var n = 0; n < 150 && editor is null; n++) { await ctx.Driver.PumpAsync(20); editor = main.OwnedWindows.OfType<BackupEditorWindow>().FirstOrDefault(); }
        Assert.NotNull(editor);
        return editor!;
    }

    private static void Click(ScenarioContext ctx, Window window, string label)
        => ClickControl(ctx, window, window.GetVisualDescendants().OfType<Button>().Single(b =>
            b.IsEffectivelyVisible && b.Content?.ToString() == label && b.IsHitTestVisible));

    /// <summary>A real pointer click, after checking the pointer would reach the control.</summary>
    private static void ClickControl(ScenarioContext ctx, Window window, Control control)
    {
        control.BringIntoView(); ctx.Driver.Pump(); window.UpdateLayout();
        Screenshots.ScreenshotDiffTests.SettleInitialTransitions(window);
        var at = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        var hit = window.InputHitTest(at);
        Assert.True(ReferenceEquals(hit, control) || hit is Visual visual && visual.GetVisualAncestors().Contains(control),
            $"The pointer at {at} would hit {hit?.GetType().Name ?? "nothing"}, not {control.GetType().Name}.");
        Assert.True(control.IsEffectivelyEnabled);
        window.MouseDown(at, MouseButton.Left); window.MouseUp(at, MouseButton.Left);
        ctx.Driver.Pump();
    }
}
