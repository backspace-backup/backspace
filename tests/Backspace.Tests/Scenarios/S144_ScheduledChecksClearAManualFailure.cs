using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// U381 (owner, 11 December 2026): a restore check of every file, run once by
/// hand, failed. The backup's scheduled checks (structure, data sample, 1%
/// restore check) decide its health once they have all passed since: until
/// then the failure stays; afterwards the card is green and its hover still
/// names the earlier failure.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S144_ScheduledChecksClearAManualFailure : ScenarioBase
{
    protected override string ScenarioName => "S144-scheduled-checks-clear-a-manual-failure";

    [AvaloniaFact] public async Task Run_S144() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var now = DateTime.UtcNow;
        var drive = new Destination { Name = "Backup drive", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("drive") };
        var server = new Backup
        {
            Name = "server", SourcePaths = { ctx.MakeSource("server", targetBytes: 4096) }, Schedule = TestSchedules.DueInAnHour(),
            LastRunStatus = BackupRunStatus.Success, LastRunStartUtc = now.AddHours(-1), LastRunEndUtc = now.AddMinutes(-55),
            LastSuccessUtc = now.AddMinutes(-55), LastRunSummary = "Backup completed",
            Checks = { new BackupCheck { Kind = CheckKind.Structure }, new BackupCheck { Kind = CheckKind.DataSample, MaximumBytes = BackupCheck.OneGiB },
                       new BackupCheck { Kind = CheckKind.TestRestore, SamplePercent = 1, MaximumBytes = BackupCheck.OneGiB } },
        };
        server.Targets.Add(new BackupTarget { DestinationId = drive.Id, StorageName = "default" });
        ServiceLocator.Config.Update(c => { c.Destinations.Add(drive); c.Backups.Add(server); });

        void Record(CheckDepth depth, BackupRunStatus status, DateTime ended, string summary)
            => ServiceLocator.Logs.AppendRun(new RunRecord
            {
                BackupId = server.Id, BackupName = server.Name,
                Kind = depth is CheckDepth.RestoreSample or CheckDepth.RestoreAllFiles ? RunKind.TestRestore : RunKind.Check,
                StartedUtc = ended.AddMinutes(-3), EndedUtc = ended, Status = status, Summary = summary,
                Checks = { new BackupCheckResult { Depth = depth, Status = status, EndedUtc = ended, TargetKey = drive.Id + "/default", DestinationName = drive.Name, Summary = summary } },
            });
        // Before: every scheduled check passed yesterday.
        Record(CheckDepth.RepositoryStructure, BackupRunStatus.Success, now.AddDays(-1), "No errors were found.");
        Record(CheckDepth.SavedDataSample, BackupRunStatus.Success, now.AddDays(-1), "No errors were found.");
        Record(CheckDepth.RestoreSample, BackupRunStatus.Success, now.AddDays(-1), "Restore check (1% of files): every file matched.");
        // Run by hand: every file, failed.
        Record(CheckDepth.RestoreAllFiles, BackupRunStatus.Failed, now.AddHours(-3), "Restore check (all files): 2 files differed from the backup.");
        // After the backup that followed: the 1% restore check passed.
        Record(CheckDepth.RestoreSample, BackupRunStatus.Success, now.AddMinutes(-50), "Restore check (1% of files): every file matched.");

        await Show(ctx, server, "fail", "only the 1% check has passed since",
            "Backup health: Restore check (all files) failed · 3h ago; the banner says it needs attention (a saved check is failing): the structure and data checks have not run since.",
            vm => Assert.Equal("A saved check is failing. Click to jump to this backup's card.", vm.AffectedBackups.Single().Tooltip));

        // The other scheduled checks pass too.
        Record(CheckDepth.RepositoryStructure, BackupRunStatus.Success, now.AddMinutes(-40), "No errors were found.");
        Record(CheckDepth.SavedDataSample, BackupRunStatus.Success, now.AddMinutes(-30), "No errors were found.");

        await Show(ctx, server, "ok", "every scheduled check has passed since",
            "Backup health green (Data check passed · 30m ago); the banner says Everything looks good; the hover names the earlier failure of the restore check (all files).",
            vm => { Assert.Equal("Everything looks good", vm.HealthHeadline); Assert.Empty(vm.AffectedBackups); },
            card => Assert.Contains("Earlier, the restore check (all files) failed 3h ago", card.VerifyDetails));
    }

    private static async Task Show(ScenarioContext ctx, Backup server, string tone, string label, string note,
        Action<BackupsViewModel> banner, Action<BackupCardViewModel>? card = null)
    {
        using var main = new MainWindowViewModel();
        var window = new MainWindow { Width = 1100, Height = 700, DataContext = main };
        var host = ctx.Driver.Show(window);
        var vm = (BackupsViewModel)host.GetVisualDescendants().OfType<BackupsView>().Single().DataContext!;
        BackupCardViewModel Card() => vm.Cards.Single(c => c.Id == server.Id);
        for (var i = 0; i < 100 && Card().VerifyClass != tone; i++) await ctx.Driver.PumpAsync(30);
        await ctx.Driver.PumpAsync(200);
        Assert.True(Card().VerifyClass == tone, $"{Card().VerifyClass} {Card().VerifyLabel} :: {Card().VerifyDetails}");
        banner(vm);
        card?.Invoke(Card());
        ctx.Report.RecordNote("Backup health hover", Card().VerifyDetails);
        ctx.Snapshot(window, label, note);
        window.Close();
    }
}
