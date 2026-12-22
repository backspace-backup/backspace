using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.ViewModels;

/// <summary>
/// Integration test for the XAML + TreeView binding path of the source
/// picker — exercises the thing the user actually clicks (the TreeView's
/// expand chevron), not the model property in isolation. A previous
/// pass tested the model's tri-state propagation but didn't prove that
/// flipping a TreeViewItem open from the UI side actually drives the
/// lazy-populate hook. This test is the missing bridge.
/// </summary>
public class SourceTreePickerIntegrationTests
{
    private readonly ITestOutputHelper _out;
    public SourceTreePickerIntegrationTests(ITestOutputHelper output) => _out = output;

    /// <summary>U438: a folder or a drive that takes long to answer (a sleeping
    /// disk, a mount out of reach) never holds the window: it says Loading and
    /// is filled when its answer comes, and nothing already backed up on it is
    /// lost by saving meanwhile.</summary>
    [AvaloniaFact]
    public async System.Threading.Tasks.Task A_folder_that_answers_late_says_Loading_and_is_filled_when_it_does()
    {
        using var ws = new TempWorkspace("treepicker-slow");
        var root = Path.Combine(ws.Root, "root");
        var deep = Path.Combine(root, "A", "Sub");
        Directory.CreateDirectory(deep);
        Directory.CreateDirectory(Path.Combine(root, "B"));
        var (lister, answerTime) = (FileSystemNode.Lister, FileSystemNode.AnswerTime);
        using var answer = new System.Threading.ManualResetEventSlim();
        try
        {
            FileSystemNode.AnswerTime = System.TimeSpan.FromMilliseconds(50);
            FileSystemNode.Lister = path => { answer.Wait(System.TimeSpan.FromSeconds(60)); return lister(path); };
            var vm = new SourceTreePickerViewModel([deep], []);
            vm.Roots.Clear();
            var node = vm.CreateRoot(root, "root");
            vm.Roots.Add(node);
            var asked = System.Diagnostics.Stopwatch.StartNew();
            node.IsExpanded = true;
            Assert.True(asked.Elapsed < System.TimeSpan.FromSeconds(20), $"The window waited {asked.Elapsed.TotalSeconds:0.0} s for the folder.");
            Assert.True(node.IsLoadingChildren);
            Assert.True(Assert.Single(node.Children).IsPlaceholder);
            Assert.Null(node.IsChecked);                     // partly ticked: the source is below it
            // Collapsed and opened again while it loads: asked once.
            node.IsExpanded = false; node.IsExpanded = true;
            Assert.Single(node.Children);
            // Saved meanwhile: the source is kept.
            vm.ConfirmCommand.Execute(null);
            Assert.Equal([deep], vm.Result);

            answer.Set();
            for (var i = 0; i < 600 && node.IsLoadingChildren; i++) { await System.Threading.Tasks.Task.Delay(50); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); }
            Assert.Equal(["A", "B"], node.Children.Select(c => c.DisplayName));
            Assert.Null(node.Children[0].IsChecked);
            Assert.False(node.Children[1].IsChecked);
            Assert.Null(node.IsChecked);
        }
        finally { answer.Set(); (FileSystemNode.Lister, FileSystemNode.AnswerTime) = (lister, answerTime); }
    }

    [AvaloniaFact]
    public async System.Threading.Tasks.Task A_drive_that_answers_late_is_listed_as_loading_and_completed_when_it_does()
    {
        using var ws = new TempWorkspace("treepicker-drive");
        var folder = Path.Combine(ws.Root, "kept");
        Directory.CreateDirectory(folder);
        var (ready, answerTime) = (SourceTreePickerViewModel.IsReady, FileSystemNode.AnswerTime);
        using var answer = new System.Threading.ManualResetEventSlim();
        try
        {
            FileSystemNode.AnswerTime = System.TimeSpan.FromMilliseconds(50);
            SourceTreePickerViewModel.IsReady = drive => { answer.Wait(System.TimeSpan.FromSeconds(60)); return ready(drive); };
            var asked = System.Diagnostics.Stopwatch.StartNew();
            var vm = new SourceTreePickerViewModel([folder], []);
            Assert.True(asked.Elapsed < System.TimeSpan.FromSeconds(20), $"The window waited {asked.Elapsed.TotalSeconds:0.0} s for the drives.");
            Assert.NotEmpty(vm.Roots);
            Assert.All(vm.Roots, r => Assert.Contains("Loading", r.DisplayName));
            vm.ConfirmCommand.Execute(null);
            Assert.Equal([folder], vm.Result);

            answer.Set();
            for (var i = 0; i < 600 && vm.Roots.Any(r => r.DisplayName.Contains("Loading")); i++) { await System.Threading.Tasks.Task.Delay(50); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); }
            var root = vm.Roots.Where(r => folder.StartsWith(r.Path, System.StringComparison.OrdinalIgnoreCase)).MaxBy(r => r.Path.Length)!;
            Assert.True(root.IsMounted);
            Assert.True(root.IsExpanded);                    // down to the source it was opened with
            Assert.Null(root.IsChecked);
            Assert.Equal(vm.Roots.Select(r => r.Path).Distinct().Count(), vm.Roots.Count);
        }
        finally { answer.Set(); (SourceTreePickerViewModel.IsReady, FileSystemNode.AnswerTime) = (ready, answerTime); }
    }

    /// <summary>U438: macOS and Linux list every mounted file system, most of
    /// them the system's own.</summary>
    [Theory]
    [InlineData("/", DriveType.Fixed, true)]
    [InlineData("/Volumes/My Passport", DriveType.Fixed, true)]
    [InlineData("/run/media/bob/Passport", DriveType.Removable, true)]
    [InlineData("/home", DriveType.Fixed, true)]
    [InlineData("/mnt/nas", DriveType.Network, true)]
    [InlineData("/System/Volumes/VM", DriveType.Fixed, false)]
    [InlineData("/proc", DriveType.Ram, false)]
    [InlineData("/sys/fs/cgroup", DriveType.Unknown, false)]
    [InlineData("/dev/shm", DriveType.Ram, false)]
    [InlineData("/run/user/1000", DriveType.Ram, false)]
    [InlineData("/snap/core22/1033", DriveType.CDRom, false)]
    [InlineData("/boot/efi", DriveType.Fixed, false)]
    public void Only_file_systems_holding_a_persons_files_are_shown(string root, DriveType type, bool shown)
    {
        if (System.OperatingSystem.IsWindows()) Assert.Skip("macOS and Linux only: mounts");
        Assert.Equal(shown, SourceTreePickerViewModel.HoldsFiles(root, type));
    }

    [AvaloniaFact]
    public void Expanding_ARoot_PopulatesChildrenInTree()
    {
        // Spin up a real tree on disk so the production enumerate path runs.
        using var ws = new TempWorkspace("treepicker");
        var rootDir = Path.Combine(ws.Root, "root");
        Directory.CreateDirectory(Path.Combine(rootDir, "A"));
        Directory.CreateDirectory(Path.Combine(rootDir, "B"));
        Directory.CreateDirectory(Path.Combine(rootDir, "A", "Sub"));

        // Shove a synthetic root into the picker VM so we don't depend on
        // real drives showing up in the test environment.
        var vm = new SourceTreePickerViewModel(initiallyChecked: System.Array.Empty<string>());
        vm.Roots.Clear();
        vm.Roots.Add(new FileSystemNode(rootDir, "root", isDirectory: true, isMounted: true));

        var window = new SourceTreePickerWindow { DataContext = vm, Width = 640, Height = 720 };
        window.Show();
        window.UpdateLayout();

        var tree = window.GetVisualDescendants().OfType<TreeView>().Single();
        var rootContainer = tree.GetLogicalDescendants().OfType<TreeViewItem>().First();
        Assert.Equal("root", (rootContainer.DataContext as FileSystemNode)?.DisplayName);
        Assert.False(((FileSystemNode)rootContainer.DataContext!).IsExpanded,
            "Precondition: root starts collapsed.");

        // Simulate the user clicking the expand chevron.
        rootContainer.IsExpanded = true;
        window.UpdateLayout();
        window.UpdateLayout();

        var node = (FileSystemNode)rootContainer.DataContext!;
        _out.WriteLine($"After UI expand: node.IsExpanded={node.IsExpanded}, Children={node.Children.Count}");

        // The critical assertion: the model's lazy-populate ran because
        // the UI expansion flowed through to the VM.
        Assert.True(node.IsExpanded,
            "TreeViewItem.IsExpanded=true should propagate to the bound FileSystemNode.IsExpanded. " +
            "If this fails, the Style Setter binding in SourceTreePickerWindow.axaml isn't wiring " +
            "the two-way flow from the container back to the data.");
        Assert.Equal(2, node.Children.Count);

        // And the TreeView re-renders the new sub-items as their own containers.
        var tviForA = rootContainer.GetLogicalDescendants().OfType<TreeViewItem>()
            .FirstOrDefault(t => (t.DataContext as FileSystemNode)?.DisplayName == "A");
        Assert.NotNull(tviForA);

        window.Close();
    }

    [AvaloniaFact]
    public void ExpandingSecondLevel_AlsoPopulates()
    {
        using var ws = new TempWorkspace("treepicker-2");
        var rootDir = Path.Combine(ws.Root, "root");
        Directory.CreateDirectory(Path.Combine(rootDir, "A", "Sub1"));
        Directory.CreateDirectory(Path.Combine(rootDir, "A", "Sub2"));

        var vm = new SourceTreePickerViewModel(initiallyChecked: System.Array.Empty<string>());
        vm.Roots.Clear();
        vm.Roots.Add(new FileSystemNode(rootDir, "root", isDirectory: true, isMounted: true));

        var window = new SourceTreePickerWindow { DataContext = vm, Width = 640, Height = 720 };
        window.Show();
        window.UpdateLayout();

        var tree = window.GetVisualDescendants().OfType<TreeView>().Single();
        var rootTvi = tree.GetLogicalDescendants().OfType<TreeViewItem>().First();

        rootTvi.IsExpanded = true;
        window.UpdateLayout();
        window.UpdateLayout();

        var aTvi = rootTvi.GetLogicalDescendants().OfType<TreeViewItem>()
            .First(t => (t.DataContext as FileSystemNode)?.DisplayName == "A");
        aTvi.IsExpanded = true;
        window.UpdateLayout();
        window.UpdateLayout();

        var aNode = (FileSystemNode)aTvi.DataContext!;
        Assert.True(aNode.IsExpanded);
        Assert.Equal(2, aNode.Children.Count);

        window.Close();
    }
}
