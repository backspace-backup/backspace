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
/// U371 (owner, 11 December 2026): "I wanted to edit the source, untick a
/// subfolder. It was misleading that I had to click add sources for that."
/// Each source in Edit backup settings (Advanced) and in the Easy steps now
/// has its own "Choose folders…", which opens the folder tree where folders
/// inside it are ticked or unticked; "Add sources…" stays for adding.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S141_ChooseFoldersOnEachSource : ScenarioBase
{
    protected override string ScenarioName => "S141-choose-folders-on-each-source";

    [AvaloniaFact] public async Task Run_S141() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var dest = new Destination { Name = "Backup drive", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("drive") };
        ServiceLocator.Config.Update(cfg => cfg.Destinations.Add(dest));
        var docs = ctx.MakeSource("docs", seed: 1, targetBytes: 100_000);
        var backup = new Backup { Name = "drive-c", SourcePaths = { docs, ctx.MakeSource("photos", seed: 2, targetBytes: 100_000) } };
        backup.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });

        // Advanced: every source offers it, bound to the folder tree.
        var vm = new BackupEditorViewModel(backup, isNew: false);
        var win = new BackupEditorWindow { DataContext = vm, Width = 980, Height = 820 };
        ctx.Driver.Show(win);
        await ctx.Driver.PumpAsync(300);
        var buttons = win.GetVisualDescendants().OfType<Button>().Where(b => b.Name == "ChangeSourceFolders").ToList();
        Assert.Equal(2, buttons.Count);
        Assert.All(buttons, b =>
        {
            Assert.Same(vm.AddSourceFromTreeCommand, b.Command);
            Assert.True(b.IsEffectivelyVisible);
            Assert.Contains("Choose folders…", b.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
        });
        ctx.Snapshot(win, "advanced editor sources",
            "Edit backup settings, Sources: each source has \"Choose folders…\" beside Remove; \"Add sources…\" below is for adding.");
        win.Close();

        // Easy steps: the same on each source.
        var onboarding = new OnboardingWindow(backup, isFirstBackup: false, isEdit: true) { Width = 900, Height = 760 };
        var easy = (OnboardingViewModel)onboarding.DataContext!;
        ctx.Driver.Show(onboarding);
        await ctx.Driver.PumpAsync(300);
        var easyButtons = onboarding.GetVisualDescendants().OfType<Button>().Where(b => b.Name == "ChangeSourceFolders").ToList();
        Assert.Equal(2, easyButtons.Count);
        Assert.All(easyButtons, b => Assert.Same(easy.AddSourceFromTreeCommand, b.Command));
        ctx.Snapshot(onboarding, "easy sources",
            "Easy steps, first step: each source has \"Choose folders…\" beside Remove.");
        onboarding.Close();
    }
}
