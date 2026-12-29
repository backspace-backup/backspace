using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>U463: two computers back up to the same storage and one changes
/// its password. On the other, the backup says to check the password in
/// Destinations, where the box could not be typed in. It can be now; a
/// password that doesn't open the storage is not saved, the right one is.</summary>
[Collection(ScenarioCollection.Name)]
public sealed class S164_StoragePasswordChangedElsewhere : ScenarioBase
{
    protected override string ScenarioName => "S164-storage-password-changed-elsewhere";

    [AvaloniaFact] public async Task Run_S164() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var engine = Assert.IsType<InMemoryBackupEngine>(ServiceLocator.Engine);
        var reference = ServiceLocator.Secrets.PutNew("s164", "the old password");
        var dest = new Destination { Name = "Shared NAS", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("nas"),
            Encrypted = true, StoragePasswordRef = reference };
        var backup = new Backup { Name = "Documents", SourcePaths = { ctx.MakeSource("Documents", 1, 1000) }, Targets = { new BackupTarget { DestinationId = dest.Id } } };
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(dest); cfg.Backups.Add(backup); });
        void Ran(BackupRunStatus status, string? error, DateTime at) => ServiceLocator.Logs.AppendRun(new RunRecord
        {
            BackupId = backup.Id, BackupName = backup.Name, StartedUtc = at, EndedUtc = at.AddMinutes(1), Status = status,
            Cells = { new CellOutcome { SourcePath = backup.SourcePaths[0], DestinationName = dest.Name, Status = status, LastError = error } },
        });
        var now = DateTime.UtcNow;
        engine.StoragePassword = "the new password";
        Window? window = null;
        try
        {
            // It worked last time: the saved password stays locked.
            Ran(BackupRunStatus.Success, null, now.AddDays(-1));
            using (var before = new DestinationEditorViewModel(dest, isNew: false))
            {
                Assert.True(before.StoragePasswordIsLocked);
                Assert.False(before.StoragePasswordRefused);
            }

            Ran(BackupRunStatus.Failed, "Fatal: wrong password or no key found", now.AddHours(-1));
            window = ctx.Driver.Show(new DestinationEditorWindow(dest, isNew: false, simplifiedMode: false));
            var vm = (DestinationEditorViewModel)window.DataContext!;
            Assert.True(vm.StoragePasswordRefused);
            Assert.True(vm.StoragePasswordEditable);
            Assert.False(vm.CanGenerateStoragePassword); // A new one would open nothing.
            await ctx.Driver.PumpAsync(200);
            var box = window.GetVisualDescendants().OfType<TextBox>().Single(b => b.PlaceholderText == "The password of its backups");
            Assert.True(box.IsEffectivelyVisible && box.IsEffectivelyEnabled);

            // A wrong one is not saved.
            box.Text = "some other password";
            Assert.Null(await vm.SaveAsync());
            Assert.StartsWith("This password doesn't open the storage", vm.SummaryError);
            Assert.Equal("the old password", ServiceLocator.Secrets.Get(reference));
            await ctx.Driver.PumpAsync(100);
            var why = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text?.StartsWith("The saved password doesn't open", StringComparison.Ordinal) == true);
            Assert.True(why.IsEffectivelyVisible);
            why.BringIntoView();
            await ctx.Driver.PumpAsync(200);
            ctx.Snapshot(window, "typed password refused",
                "The storage password can be typed, with the reason under it (the saved one doesn't open this storage, it may have been changed on another computer); the one typed doesn't open it either, so nothing was saved.");

            // Its real password is saved.
            box.Text = "the new password";
            Assert.NotNull(await vm.SaveAsync());
            Assert.Equal("the new password", ServiceLocator.Secrets.Get(reference));
        }
        finally
        {
            engine.StoragePassword = null;
            if (window is not null) { UnsavedChangesWindow.MarkSaved(window); window.Close(); }
            ServiceLocator.Secrets.Remove(reference);
        }
    }
}
