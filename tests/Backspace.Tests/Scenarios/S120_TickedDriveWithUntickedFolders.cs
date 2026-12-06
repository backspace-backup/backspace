using System;
using System.IO;
using System.Linq;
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
/// U302 (owner, 4 December 2026): ticking a drive then unticking a folder in
/// it made one source per ticked folder, so a folder made later on the drive
/// was never backed up. Now the ticked drive is the one source and the
/// unticked folder a rule. The folder list here is driven with mouse clicks
/// on its boxes (one click unticks a ticked folder: no third "partly" state
/// to click through), its answer goes to the backup editor, which shows on
/// the source what it leaves out, and removing the source removes its rules.
/// A test folder stands in for the drive.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S120_TickedDriveWithUntickedFolders : ScenarioBase
{
    protected override string ScenarioName => "S120-ticked-drive-with-unticked-folders";

    [AvaloniaFact] public async Task Run_S120() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var drive = Path.Combine(ctx.RootDir, "C");
        foreach (var f in new[] { @"Users\me\Documents", @"Users\me\Videos", @"Users\Public", "Windows", "Games", "Program Files" })
            Directory.CreateDirectory(Path.Combine(drive, f.Replace('\\', Path.DirectorySeparatorChar)));

        var picker = new SourceTreePickerWindow(Array.Empty<string>()) { Width = 760, Height = 720 };
        var vm = (SourceTreePickerViewModel)picker.DataContext!;
        vm.Roots.Clear();
        var root = vm.CreateRoot(drive, drive + "  (stands in for C:)");
        vm.Roots.Add(root);
        var owner = ctx.Driver.Show(new Window { Width = 400, Height = 300 });
        var result = picker.ShowDialog<SourcePick?>(owner);
        await ctx.Driver.PumpAsync(300);

        CheckBox Box(string path) => picker.GetVisualDescendants().OfType<CheckBox>()
            .Single(c => c.DataContext is FileSystemNode n && string.Equals(n.Path, path, StringComparison.OrdinalIgnoreCase));
        async Task ClickBox(string path)
        {
            var box = Box(path);
            box.BringIntoView();
            ctx.Driver.Pump();
            var p = box.TranslatePoint(new Point(box.Bounds.Width / 2, box.Bounds.Height / 2), picker)!.Value;
            picker.MouseDown(p, MouseButton.Left);
            picker.MouseUp(p, MouseButton.Left);
            await ctx.Driver.PumpAsync(100);
        }

        await ClickBox(drive);
        Assert.True(root.IsChecked == true, "One click ticks the drive.");
        root.IsExpanded = true;
        await ctx.Driver.PumpAsync(200);
        var windows = Path.Combine(drive, "Windows");
        await ClickBox(windows);
        Assert.True(root.Children.Single(c => c.Path == windows).IsChecked == false,
            "One click unticks a ticked folder (it used to show a dash first, a second click unticked it).");
        var users = root.Children.Single(c => c.Path == Path.Combine(drive, "Users"));
        users.IsExpanded = true;
        await ctx.Driver.PumpAsync(100);
        await ClickBox(Path.Combine(drive, "Users", "Public"));
        users.Children.Single(c => c.Path == Path.Combine(drive, "Users", "me")).IsExpanded = true;
        await ctx.Driver.PumpAsync(200);
        Assert.Null(root.IsChecked);
        ctx.Snapshot(picker, "ticked drive, two folders unticked",
            "The test drive ticked with a dash (partly), Windows and Users\\Public unticked, everything else ticked. The line under the title says a ticked folder includes folders added later.");

        Assert.True(ctx.Driver.ClickButton(picker, "Use these sources"));
        await ctx.Driver.PumpAsync(200);
        var pick = await result;
        Assert.NotNull(pick);
        Assert.Equal(new[] { drive }, pick!.Sources);
        Assert.Equal(new[] { windows, Path.Combine(drive, "Users", "Public") }.Order(), pick.Exclusions.Order());

        // The editor: one source, saying what it leaves out; the rules last.
        var backup = new Backup
        {
            Name = "Whole drive",
            SourcePaths = pick.Sources.ToList(),
            FiltersText = PickerExclusions.With("", pick.Exclusions),
        };
        var editor = new BackupEditorWindow(backup, isNew: false) { Width = 980, Height = 760 };
        var closed = editor.ShowDialog<Backup?>(owner);
        await ctx.Driver.PumpAsync(800);
        var model = (BackupEditorViewModel)editor.DataContext!;
        var chip = model.SourceChips.Single();
        Assert.Equal("Except " + Path.Combine("Users", "Public") + ", Windows", chip.Except);
        Assert.Contains(editor.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == chip.Except && t.IsEffectivelyVisible);
        ctx.Snapshot(editor, "the source says what it leaves out",
            "One source (the test drive) with a line under its size: \"Except Users\\Public, Windows\"; Remove beside it.");

        // A folder made later is in the backup; the unticked ones are not.
        var rules = FilterTranslator.CompileRules(model.FiltersText);
        Assert.False(FilterTranslator.Evaluate(rules, FilterTranslator.ResticPath(Path.Combine(drive, "Made later", "a.txt"))).Excluded);
        Assert.True(FilterTranslator.Evaluate(rules, FilterTranslator.ResticPath(Path.Combine(windows, "a.txt"))).Excluded);

        // Removing the source removes its rules.
        model.RemoveSourceCommand.Execute(drive);
        await ctx.Driver.PumpAsync(100);
        Assert.Empty(PickerExclusions.Read(model.FiltersText));
        Assert.DoesNotContain(PickerExclusions.Header, model.FiltersText);

        App.QuitRequested = true;
        editor.Close();
        App.QuitRequested = false;
        await ctx.Driver.PumpAsync(100);
        owner.Close();
    }
}
