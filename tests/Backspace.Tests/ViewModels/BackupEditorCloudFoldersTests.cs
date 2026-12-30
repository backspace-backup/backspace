using System;
using System.IO;
using System.Linq;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.ViewModels;

/// <summary>U463: in a new backup's Advanced window, the cloud folder inside
/// the chosen source lost its tick whenever the list of sources was empty for
/// a moment: at first, and at each "Change sources".</summary>
public sealed class BackupEditorCloudFoldersTests : IDisposable
{
    public void Dispose() => RecommendedFilters.ForgetCloudSyncFolders();

    [AvaloniaFact]
    public void The_tick_of_a_cloud_folder_survives_changes_of_the_sources()
    {
        using var ws = new TempWorkspace("editor-cloud");
        var cloud = new RecommendedFilters.CloudSyncFolder(RecommendedFilters.CloudSyncProvider.OneDrive, "OneDrive", ws.Sub("OneDrive"));
        RecommendedFilters.Remember([cloud]);
        var line = RecommendedFilters.CloudLine(cloud)!;
        using var editor = new BackupEditorViewModel(new Backup(), isNew: true);
        Dispatcher.UIThread.RunJobs();
        void Is(bool ticked)
        {
            Assert.Equal(ticked, Assert.Single(editor.DetectedCloudFolders).IsSelected);
            Assert.Equal(ticked, editor.FiltersText.Split('\n').Any(l => l.Trim() == line));
        }
        Assert.Empty(editor.DetectedCloudFolders); // no source yet
        editor.SourcePaths.Add(ws.Root);
        Is(true);
        void ChangeSources() { editor.SourcePaths.Clear(); editor.SourcePaths.Add(ws.Root); }
        ChangeSources();
        Is(true);
        // Unticked by hand: it stays so.
        editor.DetectedCloudFolders.Single().IsSelected = false;
        Is(false);
        ChangeSources();
        Is(false);
        editor.DetectedCloudFolders.Single().IsSelected = true;
        ChangeSources();
        Is(true);
        // Back and forth between Easy and Advanced, the source changed there.
        bool LeftOut(Backup b) => OnboardingViewModel.EasyFilters(b, skipJunk: true).Split('\n').Any(l => l.Trim() == line);
        var draft = new Backup { SourcePaths = [ws.Sub("Documents")] };
        using (var first = new BackupEditorViewModel(draft, isNew: true, openedFromEasy: true)) { Dispatcher.UIThread.RunJobs(); draft = first.BuildSnapshot(); }
        Assert.False(LeftOut(draft)); // it isn't in Documents
        draft.SourcePaths = [ws.Root];
        Assert.True(LeftOut(draft));
        using (var again = new BackupEditorViewModel(draft, isNew: true, openedFromEasy: true))
        {
            Dispatcher.UIThread.RunJobs();
            Assert.True(again.DetectedCloudFolders.Single().IsSelected);
            Assert.Contains(line, again.FiltersText);
            again.DetectedCloudFolders.Single().IsSelected = false; // on purpose
            draft = again.BuildSnapshot();
        }
        Assert.False(LeftOut(draft));
        using (var last = new BackupEditorViewModel(draft, isNew: true, openedFromEasy: true)) Assert.False(last.DetectedCloudFolders.Single().IsSelected);
        // A rule taken out in the text unticks it.
        editor.FiltersText = string.Join("\n", editor.FiltersText.Split('\n').Where(l => l.Trim() != line));
        Is(false);
    }
}
