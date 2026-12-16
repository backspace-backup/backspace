using System;
using System.Linq;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Backspace.Services;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.ViewModels;

/// <summary>
/// The right-click entry's "browse the whole backup" opens Restore's tree
/// on the item right-clicked (U405): its folders open, the item selected,
/// the rest of the revision still there to browse and search. The item
/// stays on <see cref="RestoreViewModel.ShellLaunchFilterPath"/> until the
/// wizard starts over.
/// </summary>
public class RestoreViewModelShellLaunchFilterTests
{
    [AvaloniaFact]
    public void ShellLaunchItem_opensTheTreeOnIt_andTheSearchStillSearchesEverything()
    {
        ResetConfig();
        using var vm = new RestoreViewModel();
        vm.ShellLaunchFilterPath = "Documents/letter.docx";
        var tree = ShowFiles(vm, "Documents/letter.docx", "Documents/notes.txt", "Pictures/cat.jpg");

        Assert.True(Until(() => tree.SelectedRow?.Path == "Documents/letter.docx"));
        // Its folder is open; the other folder is there, closed.
        Assert.Equal(new[] { "Documents", "Documents/letter.docx", "Documents/notes.txt", "Pictures" }, tree.Rows.Select(r => r.Path));
        Assert.True(vm.HasShellLaunchFilter);

        // A search looks through the whole revision, not only that item.
        tree.SearchText = "cat";
        _ = tree.SearchNowAsync();
        Assert.True(Until(() => tree.Hits.Select(h => h.Path).SequenceEqual(new[] { "Pictures/cat.jpg" })));
        tree.SearchText = "";
        Assert.True(tree.ShowingTree);
    }

    [AvaloniaFact]
    public void StartOver_dropsTheItemAndTheTree_soNextRunStartsClean()
    {
        ResetConfig();
        using var vm = new RestoreViewModel();
        vm.ShellLaunchFilterPath = "a";
        var tree = ShowFiles(vm, "a", "b");
        tree.SearchText = "b";

        vm.StartOverCommand.Execute(null);

        Assert.False(vm.HasShellLaunchFilter);
        Assert.Null(vm.ShellLaunchFilterPath);
        Assert.Null(vm.FileTree);
    }

    private static RestoreTree ShowFiles(RestoreViewModel vm, params string[] paths) =>
        vm.ShowTree(paths.Select(p => new RevisionTreeNode(p, false, 1, DateTime.UtcNow)));

    private static bool Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            Dispatcher.UIThread.RunJobs();
            System.Threading.Thread.Sleep(10);
        }
        return condition();
    }

    private static void ResetConfig()
    {
        if (!ServiceLocator.Initialized) ServiceLocator.InitializeCore();
        ServiceLocator.Config.Update(cfg =>
        {
            cfg.Backups.Clear();
            cfg.Destinations.Clear();
        });
    }
}
