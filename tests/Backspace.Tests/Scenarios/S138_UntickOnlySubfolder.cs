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
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// U359 (owner, 10 December 2026): "I want to select FTP but not the CCTV
/// subfolder but if I untick CCTV it also excludes the whole FTP". The
/// owner's clicks, with the mouse, in the folder list: tick FTP, untick its
/// only folder CCTV. FTP stays partly ticked and is the source; CCTV is the
/// one folder left out; FTP's own files and folders made later are backed up.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S138_UntickOnlySubfolder : ScenarioBase
{
    protected override string ScenarioName => "S138-untick-only-subfolder";

    [AvaloniaFact] public async Task Run_S138() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var documents = Path.Combine(ctx.RootDir, "Documents");
        foreach (var f in new[] { "Backspace", "Crafty", "Custom Office Templates", Path.Combine("FTP", "CCTV", "Camera 1"), "My Music", "Projects" })
            Directory.CreateDirectory(Path.Combine(documents, f));
        var ftp = Path.Combine(documents, "FTP");
        var cctv = Path.Combine(ftp, "CCTV");
        File.WriteAllText(Path.Combine(ftp, "upload.txt"), "FTP's own file");

        var picker = new SourceTreePickerWindow(Array.Empty<string>()) { Width = 760, Height = 720 };
        var vm = (SourceTreePickerViewModel)picker.DataContext!;
        vm.Roots.Clear();
        var root = vm.CreateRoot(documents, "Documents");
        vm.Roots.Add(root);
        var owner = ctx.Driver.Show(new Window { Width = 400, Height = 300 });
        var result = picker.ShowDialog<SourcePick?>(owner);
        await ctx.Driver.PumpAsync(300);

        FileSystemNode Node(FileSystemNode parent, string path) => parent.Children.Single(c => string.Equals(c.Path, path, StringComparison.OrdinalIgnoreCase));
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

        root.IsExpanded = true;
        await ctx.Driver.PumpAsync(200);
        var ftpNode = Node(root, ftp);
        ftpNode.IsExpanded = true;
        await ctx.Driver.PumpAsync(200);
        await ClickBox(ftp);
        Assert.True(ftpNode.IsChecked == true, "One click ticks FTP and CCTV inside it.");
        Assert.True(Node(ftpNode, cctv).IsChecked == true);
        await ClickBox(cctv);
        Assert.True(Node(ftpNode, cctv).IsChecked == false, "One click unticks CCTV.");
        Assert.Null(ftpNode.IsChecked); // Partly ticked: FTP itself stays in the backup.
        Assert.Null(root.IsChecked);
        ctx.Snapshot(picker, "FTP ticked, CCTV left out",
            "FTP partly ticked (a filled square), CCTV inside it unticked, the other folders of Documents unticked. Before the fix, unticking CCTV unticked FTP as well.");

        Assert.True(ctx.Driver.ClickButton(picker, "Use these sources"));
        await ctx.Driver.PumpAsync(200);
        var pick = await result;
        Assert.NotNull(pick);
        Assert.Equal(new[] { ftp }, pick!.Sources);
        Assert.Equal(new[] { cctv }, pick.Exclusions);
        var rules = FilterTranslator.CompileRules(PickerExclusions.With("", pick.Exclusions));
        Assert.False(FilterTranslator.Evaluate(rules, FilterTranslator.ResticPath(Path.Combine(ftp, "upload.txt"))).Excluded);
        Assert.False(FilterTranslator.Evaluate(rules, FilterTranslator.ResticPath(Path.Combine(ftp, "Made later", "a.txt"))).Excluded);
        Assert.True(FilterTranslator.Evaluate(rules, FilterTranslator.ResticPath(Path.Combine(cctv, "Camera 1", "clip.mp4"))).Excluded);
        ctx.Report.RecordNote("Result", "Sources: FTP. Left out: FTP\\CCTV. FTP's own file and a folder made later are backed up; a clip in CCTV is not.");

        // Reopened with that backup: FTP still partly ticked, CCTV unticked.
        var again = new SourceTreePickerWindow(pick.Sources, pick.Exclusions) { Width = 760, Height = 720 };
        var vm2 = (SourceTreePickerViewModel)again.DataContext!;
        vm2.Roots.Clear();
        var root2 = vm2.CreateRoot(documents, "Documents");
        vm2.Roots.Add(root2);
        var reopened = again.ShowDialog<SourcePick?>(owner);
        await ctx.Driver.PumpAsync(200);
        root2.IsExpanded = true;
        await ctx.Driver.PumpAsync(200);
        var ftp2 = Node(root2, ftp);
        ftp2.IsExpanded = true;
        await ctx.Driver.PumpAsync(200);
        Assert.Null(ftp2.IsChecked);
        Assert.True(Node(ftp2, cctv).IsChecked == false);
        Assert.True(ctx.Driver.ClickButton(again, "Use these sources"));
        await ctx.Driver.PumpAsync(200);
        var same = await reopened;
        Assert.Equal(new[] { ftp }, same!.Sources);
        Assert.Equal(new[] { cctv }, same.Exclusions);
    }
}
