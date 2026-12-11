using System.Linq;
using System.Threading.Tasks;
using Avalonia;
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
/// Then: a "Choose folders…" on each source was misleading too, since it
/// showed the tree of every source; "Add sources…" should become "Change
/// sources…", without a + icon, since that is what it does. Both in Edit
/// backup settings (Advanced) and the Easy steps; with no source yet it says
/// "Add sources…". The tree it opens has the sources and the folders left
/// out inside them ticked as saved (S138 reopens it that way).
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S141_ChangeSources : ScenarioBase
{
    protected override string ScenarioName => "S141-change-sources";

    [AvaloniaFact] public async Task Run_S141() => await Run();

    private static Button ChangeButton(Control root, object command, string label)
    {
        Assert.Empty(root.GetVisualDescendants().OfType<Button>().Where(b => b.Name == "ChangeSourceFolders"));
        var texts = root.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.DoesNotContain("Choose folders…", texts);
        var button = Assert.Single(root.GetVisualDescendants().OfType<Button>(), b => b.Name == "ChangeSources");
        Assert.Same(command, button.Command);
        Assert.True(button.IsEffectivelyVisible);
        Assert.Contains(label, button.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
        // The pencil while it changes sources, the + while there are none to change (owner on U371).
        var icons = button.GetVisualDescendants().OfType<PathIcon>().Where(i => i.IsEffectivelyVisible).ToList();
        var icon = Assert.Single(icons);
        Assert.Same(Application.Current!.FindResource(label == "Add sources…" ? "Icon.Plus" : "Icon.Edit"), icon.Data);
        Assert.DoesNotContain(label == "Add sources…" ? "Change sources…" : "Add sources…", button.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
        return button;
    }

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var dest = new Destination { Name = "Backup drive", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("drive") };
        ServiceLocator.Config.Update(cfg => cfg.Destinations.Add(dest));
        var docs = ctx.MakeSource("docs", seed: 1, targetBytes: 100_000);
        var backup = new Backup { Name = "drive-c", SourcePaths = { docs, ctx.MakeSource("photos", seed: 2, targetBytes: 100_000) } };
        backup.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });

        // Advanced: one "Change sources…" below the sources, none on each source.
        var vm = new BackupEditorViewModel(backup, isNew: false);
        var win = new BackupEditorWindow { DataContext = vm, Width = 980, Height = 820 };
        ctx.Driver.Show(win);
        await ctx.Driver.PumpAsync(300);
        ChangeButton(win, vm.AddSourceFromTreeCommand, "Change sources…");
        ctx.Snapshot(win, "advanced editor sources",
            "Edit backup settings, Sources: the two sources with Remove only, and \"Change sources…\" (pencil icon) below, beside \"Add single folder…\".");
        // Removing every source: the button says "Add sources…" again, with the + icon.
        vm.SourcePaths.Clear();
        await ctx.Driver.PumpAsync(100);
        ChangeButton(win, vm.AddSourceFromTreeCommand, "Add sources…");
        ctx.Snapshot(win, "advanced editor no sources",
            "Edit backup settings with no source: \"Add sources…\" with the + icon, as before U371.");
        win.Close();

        // Easy steps: the same.
        var onboarding = new OnboardingWindow(backup, isFirstBackup: false, isEdit: true) { Width = 900, Height = 760 };
        var easy = (OnboardingViewModel)onboarding.DataContext!;
        ctx.Driver.Show(onboarding);
        await ctx.Driver.PumpAsync(300);
        ChangeButton(onboarding, easy.AddSourceFromTreeCommand, "Change sources…");
        ctx.Snapshot(onboarding, "easy sources",
            "Easy steps, first step: the two sources with Remove only, and \"Change sources…\" below.");
        easy.SourceChips.Clear();
        await ctx.Driver.PumpAsync(100);
        ChangeButton(onboarding, easy.AddSourceFromTreeCommand, "Add sources…");
        ctx.Snapshot(onboarding, "easy no sources",
            "Easy steps with no source: \"Add sources…\" with the + icon.");
        onboarding.Close();
    }
}
