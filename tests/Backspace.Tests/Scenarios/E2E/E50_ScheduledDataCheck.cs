using System;
using Avalonia;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios.E2E;

[Collection(ScenarioCollection.Name)]
public sealed class E50_ScheduledDataCheck(ITestOutputHelper output) : BackupE2EBase(output)
{
    protected override string ScenarioName => "E50-scheduled-data-check";
    [AvaloniaFact] public Task Run_E50() => Run();

    protected override async Task RunE2EAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        using var deadline = TestHelpers.TestTime.Deadline(TimeSpan.FromMinutes(5));
        var source = Path.Combine(ctx.SourcesDir, "documents"); Directory.CreateDirectory(source);
        File.WriteAllBytes(Path.Combine(source, "photo.bin"), RandomNumberGenerator.GetBytes(256 * 1024));
        var destination = new Destination { Name = "Disposable encrypted archive", Kind = DestinationKind.LocalFolder,
            PathOrSubpath = ctx.MakeLocalDestination("repository"), Encrypted = true,
            StoragePasswordRef = ServiceLocator.Secrets.PutNew("e50", Guid.NewGuid().ToString("N")) };
        var backup = new Backup { Name = "Documents", UseVss = false, VssDisabledAcknowledged = true,
            AbortOnMeteredNetwork = false, SourcePaths = { source }, Targets = { new() { DestinationId = destination.Id } },
            LastSuccessUtc = DateTime.UtcNow, // backed up below by the engine itself: checks wait for a recorded backup (U257)
            PruneSchedule = new(), Checks = { new BackupCheck { Kind = CheckKind.Structure, Schedule = new() { Frequency = ScheduleFrequency.Monthly } } } };
        ServiceLocator.Config.Update(c => { c.Backups.Add(backup); c.Destinations.Add(destination); });
        Assert.Equal(BackupRunStatus.Success,
            (await fixture.Engine.BackupPruneCheckAsync(backup, source, destination, "default", deadline.Token)).Status);
        var structureOnly = await ServiceLocator.Orchestrator.RunCheckAsync(backup, backup.Checks[0], deadline.Token);
        Assert.Equal(BackupRunStatus.Success, structureOnly.Status);
        Assert.Contains("were not downloaded", Assert.Single(structureOnly.Cells).Summary);
        Assert.StartsWith("Structure check passed in ", structureOnly.Summary);

        // U179: a data sample is its own entry, added with "Add a check".
        var editor = new BackupEditorViewModel(backup, false);
        Assert.DoesNotContain(editor.Checks, c => c.Kind == CheckKind.DataSample);
        var window = ctx.Driver.Show(new BackupEditorWindow { DataContext = editor, Width = 1024, Height = 768 });
        window.GetVisualDescendants().OfType<TabControl>().First().SelectedIndex = 1;
        window.FindControl<TabControl>("ScheduleSubTabs")!.SelectedIndex = 2; // Checks (U228)
        await ctx.Driver.PumpAsync(100);
        var add = window.FindControl<Button>("AddDataSample")!;
        add.BringIntoView();
        await ctx.Driver.PumpAsync(120);
        add.Command!.Execute(add.CommandParameter);
        await ctx.Driver.PumpAsync(100);
        Assert.Contains(editor.Checks, c => c.Kind == CheckKind.DataSample);
        var saved = editor.CommitToWorking(); Assert.NotNull(saved);
        var sample = saved.Checks.Single(c => c.Kind == CheckKind.DataSample);
        ServiceLocator.Config.Update(c => c.Backups.Single(b => b.Id == backup.Id).Checks = saved.Checks);
        Assert.Contains(new BackupEditorViewModel(saved, false).Checks, c => c.Kind == CheckKind.DataSample);
        ctx.Snapshot(window, "data-sample-added", "The data sample was added as its own check, beside the structure check.");
        window.Close();

        // Today's source is allowed to differ from the immutable saved backup.
        File.WriteAllText(Path.Combine(source, "photo.bin"), "A newer local version is not backup corruption.");
        var healthy = await ServiceLocator.Orchestrator.RunCheckAsync(backup, sample, deadline.Token);
        Assert.True(healthy.Status == BackupRunStatus.Success, string.Join("\n", healthy.Cells.Select(c => c.Summary).Concat(healthy.Errors)));
        Assert.Contains("sample of saved data", Assert.Single(healthy.Cells).Summary);
        Assert.Contains("not a full-data check", healthy.Cells[0].Summary);
        ctx.Report.RecordNote("Real sample and changed local file", "The scheduler's production check path invoked the bundled restic, sized and read a data sample, and succeeded. Changing the original file did not produce a corruption warning. The result explicitly says this is not a full-data check.");

        // Only a disposable repository is damaged, and its original bytes are
        // restored in finally. Length corruption is deterministic even when a
        // random sample selects another pack: the structure pass must reject it.
        var pack = Directory.GetFiles(destination.PathOrSubpath, "*", SearchOption.AllDirectories)
            .Where(p => Path.GetFileName(p).Length == 64 && p.Contains(Path.DirectorySeparatorChar + "data" + Path.DirectorySeparatorChar))
            .OrderByDescending(p => new FileInfo(p).Length).First();
        var original = File.ReadAllBytes(pack);
        try
        {
            PlatformTest.Overwrite(pack, original[..(original.Length / 2)]);
            var damaged = await ServiceLocator.Orchestrator.RunCheckAsync(backup, sample, deadline.Token);
            Assert.Equal(BackupRunStatus.Failed, damaged.Status);
            Assert.NotEmpty(damaged.Errors);
            Assert.Equal(BackupRunStatus.Failed, ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).Single(r => r.Id == damaged.Id).Status);
            ctx.Report.RecordNote("Damaged repository is not successful", "A saved data pack was deliberately truncated in the disposable repository. The same production check path reported Failed and preserved the failure in history. This proves failure handling; because pack size is invalid, it does not prove every possible byte corruption would be selected by a 1% random sample.");
        }
        finally { PlatformTest.Overwrite(pack, original); }
        var recovered = await ServiceLocator.Orchestrator.RunCheckAsync(backup, sample, deadline.Token);
        Assert.Equal(BackupRunStatus.Success, recovered.Status);
        ctx.Report.RecordNote("Proof limits", "Real encrypted local repository and production check coordinator. Interface input and screenshots use headless Avalonia. This did not launch a Windows scheduled task, change real schedules, or measure live-cloud traffic. Random sampling can miss damage outside the selected packs.");
    }
}
