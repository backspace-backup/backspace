using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>U332 (owner, 7 December 2026: "Address ALL the gaps"): Settings →
/// Administrator access is on every system. On macOS and Linux it offers the
/// background service with a password prompt and says what it does there.
/// The setup here is a stand-in, so the test computer is left alone; the
/// real service is set up and removed by UnixBackgroundServiceTests on
/// GitHub's Mac and Linux runners.</summary>
[Collection(ScenarioCollection.Name)]
public sealed class S132_BackgroundServiceEverywhere : ScenarioBase
{
    protected override string ScenarioName => "S132-background-service-everywhere";

    [AvaloniaFact] public async Task Run_S132() => await Run();

    private sealed class StandIn : IBackgroundBackupSetup
    {
        public BackgroundBackupStatus State = new(BackgroundBackupState.Off, OperatingSystem.IsWindows()
            ? "Scheduled backups run while you're signed in, without snapshots."
            : Backspace.Services.Platform.Unix.UnixBackgroundBackupSetup.OffDetail);
        public int Applied;
        public Task<BackgroundBackupStatus> InspectAsync() => Task.FromResult(State);
        public Task ApplyAsync()
        {
            Applied++;
            State = new(BackgroundBackupState.Ready, OperatingSystem.IsWindows()
                ? "Backups also run on schedule when nobody is signed in."
                : Backspace.Services.Platform.Unix.UnixBackgroundBackupSetup.ReadyDetail, CanRemove: true);
            return Task.CompletedTask;
        }
    }

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var setup = new StandIn();
        var access = new BackgroundBackupViewModel(setup);
        var vm = new SettingsViewModel(null, access);
        var host = new Window { Width = 1100, Height = 900, Content = new SettingsView { DataContext = vm } };
        ctx.Driver.Show(host);
        await access.RefreshAsync(); ctx.Driver.Pump();
        var card = host.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "AutomaticBackupsCard");
        Assert.True(card.IsVisible);
        var section = host.GetVisualDescendants().OfType<Expander>().Single(e => e.Name == "AdministratorAccessSection");
        section.IsExpanded = true; ctx.Driver.Pump();
        Assert.Equal(OperatingSystem.IsWindows() ? "Files that are open may be skipped" : "Backups run only while you're signed in", access.Title);
        Assert.Equal(OperatingSystem.IsWindows() ? "Windows asks you to approve this once."
            : OperatingSystem.IsMacOS() ? "macOS asks for your password once." : "The system asks for your password once.", access.ActionHint);
        Assert.True(access.HasAction);
        ctx.Snapshot(host, "administrator access offered",
            "Settings, Administrator access, off: on macOS and Linux 'Backups run only while you're signed in', what the service would do, " +
            "and 'Allow administrator access' with who asks for the password on this system.");

        await access.ApplyCommand.ExecuteAsync(null); ctx.Driver.Pump();
        Assert.Equal(1, setup.Applied);
        Assert.True(access.IsOn);
        Assert.Equal(OperatingSystem.IsWindows() ? "Files in use are included" : "Backups run even when you're signed out", access.Title);
        Assert.True(access.CanRemove);
        Assert.DoesNotContain(OperatingSystem.IsWindows() ? "macOS" : "Windows", access.Title + access.Detail + access.RemoveHint);
        section.IsExpanded = true; ctx.Driver.Pump();
        ctx.Snapshot(host, "administrator access on",
            "Access on: the service runs scheduled backups whether or not you're signed in (on a Mac, with the Full Disk Access note), " +
            "with Remove access beside it.");
        host.Close();
    }
}
