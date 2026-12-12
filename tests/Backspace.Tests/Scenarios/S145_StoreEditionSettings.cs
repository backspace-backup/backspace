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

/// <summary>
/// U354: the Microsoft Store edition keeps its settings in the home folder
/// (its program folder is read-only), leaves updates to the Store, and says
/// in Startup and tray what it doesn't have yet (sign-in start, right-click
/// restore, administrator access) instead of showing options that would do
/// nothing. The .exe shows those options exactly as before.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S145_StoreEditionSettings : ScenarioBase
{
    protected override string ScenarioName => "S145-store-edition-settings";

    [AvaloniaFact] public async Task Run_S145() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        if (!OperatingSystem.IsWindows()) ctx.Skip("Windows only: the Microsoft Store edition is a Windows package");

        // The .exe: the options are there, no Store line, updates offered.
        await Check(ctx, store: false);
        // The Store edition, as the package's identity makes it.
        Environment.SetEnvironmentVariable("BACKSPACE_STORE_EDITION", "1");
        try { await Check(ctx, store: true); }
        finally { Environment.SetEnvironmentVariable("BACKSPACE_STORE_EDITION", null); }
    }

    private static async Task Check(ScenarioContext ctx, bool store)
    {
        var home = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Backspace", "Backspace.config");
        Assert.Equal(store, StoreEdition.IsPackaged);
        Assert.Equal(store, string.Equals(AppPaths.OwnConfigRoot, home, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(!store, string.Equals(AppPaths.OwnConfigRoot, System.IO.Path.Combine(AppPaths.ExeDirectory, AppPaths.AppFolderName), StringComparison.OrdinalIgnoreCase));

        using var main = new MainWindowViewModel();
        var host = ctx.Driver.Show(new MainWindow { Width = 1100, Height = 900, DataContext = main });
        main.SelectedNav = NavItem.Settings;
        await ctx.Driver.PumpAsync(300);
        var settings = host.GetVisualDescendants().OfType<SettingsView>().Single();
        var section = settings.FindControl<Expander>("StartupAndTraySection")!;
        section.IsExpanded = true;
        await ctx.Driver.PumpAsync(300);
        section.BringIntoView();
        await ctx.Driver.PumpAsync(200);

        var limits = settings.FindControl<TextBlock>("StoreEditionLimits")!;
        Assert.Equal(store, limits.IsEffectivelyVisible);
        Assert.Equal(!store, settings.FindControl<CheckBox>("StartAtSignInBox")!.IsEffectivelyVisible);
        Assert.Equal(!store, settings.FindControl<CheckBox>("RightClickRestoreBox")!.IsEffectivelyVisible);
        Assert.Equal(!store, settings.FindControl<Border>("AppUpdatesCard")!.IsEffectivelyVisible);
        Assert.Equal(!store, settings.FindControl<Border>("AutomaticBackupsCard")!.IsEffectivelyVisible);
        Assert.Equal(!store, main.Settings.BackgroundBackups.Supported);
        Assert.Equal(!store, ShellIntegrationService.IsSupportedOnThisPlatform);
        if (store)
        {
            Assert.Contains("doesn't start by itself when you sign in", limits.Text);
            Assert.Contains("administrator access", limits.Text);
            // Nothing would start it again at sign-in.
            Assert.Equal("Nothing runs until you open Backspace again.", main.Settings.QuitBehaviorExplanation);
            ctx.Snapshot(host, "store edition startup and tray",
                "Microsoft Store edition: Startup and tray says it doesn't start at sign-in yet and has no right-click restore or administrator access; no Administrator access or App updates section.");
        }
        else
            ctx.Snapshot(host, "exe startup and tray",
                "The .exe as before: Start when I sign in and right-click restore offered, no Store line.");
    }
}
