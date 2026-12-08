using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Backspace.Services.Platform.Unix;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>U336 and U339 (owner, 7 December 2026: "Address ALL the gaps"):
/// the right-click "Restore an older version" and "Remove Backspace from this
/// computer" are in Settings on every system, named for it. On macOS and
/// Linux the switch writes and removes the real entries (in a test home
/// folder); on Windows it is only shown, so the developer's Explorer menu is
/// left alone.</summary>
[Collection(ScenarioCollection.Name)]
public sealed class S131_RightClickAndRemovalEverywhere : ScenarioBase
{
    protected override string ScenarioName => "S131-right-click-and-removal";

    [AvaloniaFact] public async Task Run_S131() => await Run();

    protected override Task RunAsync(ScenarioContext ctx)
    {
        using var home = new TempWorkspace("s131-home");
        var savedHome = UnixShellIntegration.Home;
        try
        {
            UnixShellIntegration.Home = home.Root;
            var vm = new SettingsViewModel();
            var host = new Window { Width = 1100, Height = 900, Content = new SettingsView { DataContext = vm } };
            ctx.Driver.Show(host);
            var section = host.GetVisualDescendants().OfType<Expander>()
                .Single(e => e.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Startup and tray"));
            section.IsExpanded = true; ctx.Driver.Pump();
            section.BringIntoView(); ctx.Driver.Pump();
            var box = host.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Name == "RightClickRestoreBox");
            var expected = OperatingSystem.IsWindows() ? "Restore an older version from Explorer's right-click menu"
                : OperatingSystem.IsMacOS() ? "Restore an older version from Finder's right-click menu (Quick Actions)"
                : "Restore an older version from the file manager's right-click menu (GNOME Files, Dolphin, Nemo, Caja)";
            Assert.Equal(expected, box.Content);

            if (!OperatingSystem.IsWindows())
            {
                Assert.False(box.IsChecked);
                box.IsChecked = true; ctx.Driver.Pump();
                Assert.Equal("", vm.RightClickRestoreDetail);
                Assert.True(UnixShellIntegration.IsInstalled());
                foreach (var entry in UnixShellIntegration.Entries(OperatingSystem.IsMacOS()))
                    Assert.True(File.Exists(entry) || Directory.Exists(entry), entry);
            }
            ctx.Snapshot(host, "right-click entry in settings",
                "Startup and tray: the right-click entry is named for this system (Explorer, Finder's Quick Actions, or the Linux file managers) " +
                "and, on macOS and Linux, ticked: the entries were just written.");
            if (!OperatingSystem.IsWindows())
            {
                box.IsChecked = false; ctx.Driver.Pump();
                Assert.False(UnixShellIntegration.IsInstalled());

                // U349 (owner, 8 December 2026): the first backup's setup added
                // the entry while Settings was already open, and Settings still
                // showed it off. The setup's own call, with this Settings open:
                Assert.True(Backspace.Services.ShellIntegrationService.Install());
                ctx.Driver.Pump();
                Assert.True(box.IsChecked);
                Assert.True(UnixShellIntegration.IsInstalled());
                Assert.True(Backspace.Services.ShellIntegrationService.Uninstall());
                ctx.Driver.Pump();
                Assert.False(box.IsChecked);
                Assert.False(UnixShellIntegration.IsInstalled());
            }

            var title = host.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == vm.RemoveFromPcTitle);
            Assert.Equal(OperatingSystem.IsWindows() ? "Remove Backspace from this PC" : "Remove Backspace from this computer", title.Text);
            Assert.True(vm.CanRemoveFromPc);
            Assert.Equal(OperatingSystem.IsWindows(), vm.CanUninstallWinFsp);
            Assert.Contains(OperatingSystem.IsMacOS() ? "Finder's Quick Actions" : OperatingSystem.IsLinux() ? "file managers' right-click menus" : "Explorer's right-click menu",
                vm.RemoveFromPcSummary);
            var card = title.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("settings-card"));
            card.BringIntoView(); ctx.Driver.Pump();
            ctx.Snapshot(host, "remove from this computer",
                "The removal card on this system: 'this computer' on macOS and Linux, with no WinFsp box there. " +
                "Its confirmation lists the sign-in entry, the right-click entries and the local folder.");
            host.Close();
        }
        finally { UnixShellIntegration.Home = savedHome; }
        return Task.CompletedTask;
    }
}
