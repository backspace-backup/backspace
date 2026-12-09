using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// U338 (owner, 9 December 2026: "OK build this"): on Linux, a backup whose
/// source is on ext4 or xfs without LVM gets snapshots through blksnap. Settings
/// offers Install snapshot support while it's missing; with Secure Boot on, it
/// then shows the one-time password and the steps to enroll the key at the next
/// start. The module's state is a stand-in here (the real install runs on
/// GitHub's Ubuntu in UnixFileSnapshotsTests).
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S136_SnapshotModuleOffer : ScenarioBase
{
    protected override string ScenarioName => "S136-snapshot-module-offer";
    [AvaloniaFact] public async Task Run_S136() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var backend = new On();
        BackgroundBackupViewModel.SetupOverride = () => backend;
        (bool Available, string? Mok, string[] Sources) module = (false, null, new[] { "/home/sam" });
        BackgroundBackupViewModel.SnapshotModuleOverride = () => (module.Available, module.Mok, module.Sources);
        try
        {
            using var settings = new SettingsViewModel();
            var vm = settings.BackgroundBackups;
            await vm.RefreshAsync();
            var view = new SettingsView { DataContext = settings };
            var window = ctx.Driver.Show(new Window { Width = 1100, Height = 760, Content = view });
            await ctx.Driver.PumpAsync(150);

            // 1. Missing: the offer, with its button.
            Assert.True(vm.NeedsAttention);
            Assert.True(vm.CanInstallSnapshotModule);
            Assert.Contains("/home/sam", vm.SnapshotModuleOffer);
            var offer = view.FindControl<Border>("SnapshotModuleOffer")!;
            offer.BringIntoView(); await ctx.Driver.PumpAsync(150);
            Assert.True(offer.IsEffectivelyVisible);
            Assert.True(view.FindControl<Button>("InstallSnapshotModule")!.IsEffectivelyVisible);
            ctx.Snapshot(window, "install offer",
                "Settings › the background service card: a notice saying /home/sam is on ext4 or xfs without LVM, which Linux can't snapshot by itself, that Veeam's open-source blksnap module adds snapshots, and what installing it adds; an Install snapshot support button and \"The system asks for your password. It takes a few minutes.\"");

            // 2. Built, Secure Boot on: the one-time password and the steps.
            module = (false, "48213097", new[] { "/home/sam" });
            await vm.RefreshAsync(); await ctx.Driver.PumpAsync(150);
            Assert.False(vm.CanInstallSnapshotModule);
            Assert.Contains("48213097", vm.SnapshotModuleOffer);
            Assert.Contains("Enroll MOK", vm.SnapshotModuleOffer);
            Assert.False(view.FindControl<Button>("InstallSnapshotModule")!.IsEffectivelyVisible);
            offer.BringIntoView(); await ctx.Driver.PumpAsync(150);
            ctx.Snapshot(window, "secure boot steps",
                "The same notice after installing with Secure Boot on: restart, choose Enroll MOK, Continue, Yes, type the password 48213097, Reboot. No button.");

            // Negative: loaded, nothing to offer.
            module = (true, null, new[] { "/home/sam" });
            await vm.RefreshAsync(); await ctx.Driver.PumpAsync(100);
            Assert.Equal("", vm.SnapshotModuleOffer);
            Assert.False(offer.IsEffectivelyVisible);
            // Negative: no source needs it.
            module = (false, null, Array.Empty<string>());
            await vm.RefreshAsync();
            Assert.Equal("", vm.SnapshotModuleOffer);
            window.Close();
            ctx.Report.RecordNote("Limits", "Headless Avalonia with stand-ins for the service and the module's state; the real install, snapshot and cleanup run on GitHub's Ubuntu (UnixFileSnapshotsTests.Linux_ext4_with_blksnap...).");
        }
        finally
        {
            BackgroundBackupViewModel.SetupOverride = null;
            BackgroundBackupViewModel.SnapshotModuleOverride = null;
        }
    }

    private sealed class On : IBackgroundBackupSetup
    {
        public Task<BackgroundBackupStatus> InspectAsync() =>
            Task.FromResult(new BackgroundBackupStatus(BackgroundBackupState.Ready, "Backups also run on schedule when nobody is signed in.", true));
        public Task ApplyAsync() => Task.CompletedTask;
    }
}
