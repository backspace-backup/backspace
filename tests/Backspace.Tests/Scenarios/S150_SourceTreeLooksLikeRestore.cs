using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// U406 (owner, 16 December 2026, "start U406"): the tree where a backup's
/// sources are chosen takes the look of Restore's tree: a drive icon with its
/// free space, folder icons, compact rows, a partly filled box for a folder
/// with some of it ticked, and Space ticks the row selected, as in Restore.
/// A test folder stands in for the drive.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S150_SourceTreeLooksLikeRestore : ScenarioBase
{
    protected override string ScenarioName => "S150-source-tree-looks-like-restore";

    [AvaloniaFact] public async Task Run_S150() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var drive = Path.Combine(ctx.RootDir, "C");
        foreach (var f in new[] { "Users/me/Documents", "Users/me/Pictures", "Users/me/Videos", "Users/Public", "Windows", "Program Files" })
            Directory.CreateDirectory(Path.Combine(drive, f.Replace('/', Path.DirectorySeparatorChar)));

        var picker = new SourceTreePickerWindow(Array.Empty<string>()) { Width = 760, Height = 620 };
        var vm = (SourceTreePickerViewModel)picker.DataContext!;
        vm.Roots.Clear();
        var root = vm.CreateRoot(drive, "C: (Local disk)");
        root.FreeBytes = 412L * 1024 * 1024 * 1024;
        vm.Roots.Add(root);
        ctx.Driver.Show(picker);
        await ctx.Driver.PumpAsync(200);

        root.IsExpanded = true;
        await ctx.Driver.PumpAsync(100);
        var users = root.Children.Single(c => c.DisplayName == "Users");
        users.IsExpanded = true;
        await ctx.Driver.PumpAsync(100);
        var me = users.Children.Single(c => c.DisplayName == "me");
        me.IsExpanded = true;
        await ctx.Driver.PumpAsync(200);

        // Space ticks the row selected.
        var tree = picker.FindControl<TreeView>("SourceTree")!;
        var documents = me.Children.Single(c => c.DisplayName == "Documents");
        tree.SelectedItem = documents;
        await ctx.Driver.PumpAsync(100);
        picker.GetVisualDescendants().OfType<TreeViewItem>().Single(i => i.DataContext == documents).Focus();
        picker.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
        await ctx.Driver.PumpAsync(100);
        Assert.True(documents.IsChecked == true, "Space ticks the folder selected.");
        me.Children.Single(c => c.DisplayName == "Pictures").IsChecked = true;
        await ctx.Driver.PumpAsync(100);
        // Their folders show partly ticked; the drive shows its free space.
        Assert.Null(me.IsChecked);
        Assert.Null(root.IsChecked);
        Assert.Equal("412 GB", root.FreeLabel);
        Assert.True(root.IsDrive);
        Assert.True(documents.IsFolder);

        ctx.Snapshot(picker, "sources tree like restore",
            "The drive with its icon and free space, folders with folder icons in compact rows; Documents (ticked with Space) and Pictures ticked, so me, Users and the drive show a partly filled box; Documents highlighted as selected.");

        picker.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
        await ctx.Driver.PumpAsync(100);
        Assert.True(documents.IsChecked == false, "Space again unticks it.");
        picker.Close();
    }
}
