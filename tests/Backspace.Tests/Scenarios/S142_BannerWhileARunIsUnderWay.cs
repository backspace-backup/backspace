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
/// U379 (owner, 11 December 2026): local_c had finished with warnings; after
/// the update it ran again and the banner said "All 2 backups are healthy ·
/// Last successful run: now" though there were 3 backups and nothing had just
/// succeeded. A backup running keeps its last completed result in the banner
/// until the run ends, and "Last successful run" is the last run that
/// succeeded, not the one under way.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S142_BannerWhileARunIsUnderWay : ScenarioBase
{
    protected override string ScenarioName => "S142-banner-while-a-run-is-under-way";

    [AvaloniaFact] public async Task Run_S142() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var now = DateTime.UtcNow;
        var drive = new Destination { Name = "Backup drive", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("drive") };
        Backup Make(string name, double hoursAgo, BackupRunStatus status)
        {
            var end = now.AddHours(-hoursAgo);
            var b = new Backup { Name = name, SourcePaths = { ctx.MakeSource(name, targetBytes: 4096) },
                Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Daily, TimeOfDay = now.ToLocalTime().AddHours(-hoursAgo).TimeOfDay },
                LastRunStatus = status, LastRunStartUtc = end.AddMinutes(-15), LastRunEndUtc = end,
                LastSuccessUtc = status == BackupRunStatus.Success ? end : end.AddDays(-1),
                LastRunSummary = status == BackupRunStatus.Warning ? "1 file or folder couldn't be read" : "Backup completed" };
            b.Targets.Add(new BackupTarget { DestinationId = drive.Id, StorageName = "default" });
            return b;
        }
        var warned = Make("local_c", 5, BackupRunStatus.Warning);
        var good = Make("local_d", 5, BackupRunStatus.Success);
        var other = Make("local_dropbox", 3, BackupRunStatus.Success);
        ServiceLocator.Config.Update(cfg =>
        {
            cfg.Destinations.Add(drive);
            cfg.Backups.Add(warned); cfg.Backups.Add(good); cfg.Backups.Add(other);
        });

        using var main = new MainWindowViewModel();
        var host = ctx.Driver.Show(new MainWindow { Width = 1300, Height = 900, DataContext = main });
        var vm = (BackupsViewModel)host.GetVisualDescendants().OfType<BackupsView>().Single().DataContext!;
        BackupCardViewModel Card(Backup b) => vm.Cards.Single(c => c.Id == b.Id);
        // The banner reads the saved results first ("Reading backup health…");
        // on a busy machine that took longer than a fixed pause (GitHub's
        // Windows, 11 December 2026). Wait for it, up to 10 s.
        async Task HealthRead()
        {
            for (var waited = 0; waited < 10_000 && vm.HealthHeadline == "Reading backup health…"; waited += 100)
                await ctx.Driver.PumpAsync(100);
        }
        await ctx.Driver.PumpAsync(300);
        await HealthRead();
        Assert.Equal("warn", vm.HealthClass);
        Assert.Equal("1 backup finished with warnings", vm.HealthHeadline);

        // local_c runs again, as after the owner's update: the warning stays until it ends.
        Card(warned).SetRunning(now.AddSeconds(-55));
        await ctx.Driver.PumpAsync(200);
        Assert.Equal("warn", vm.HealthClass);
        Assert.Equal("1 backup finished with warnings", vm.HealthHeadline);
        Assert.DoesNotContain("healthy", vm.HealthHeadline);
        Assert.Equal("local_c", Assert.Single(vm.AffectedBackups).Name);
        Assert.Equal("Last activity: now", vm.HealthDetail);
        ctx.Snapshot(host, "warned-backup-running",
            "local_c runs again (Running · 55s); the banner still says 1 backup finished with warnings, with a local_c pill, and Last activity: now, not All 2 backups are healthy.");

        // The negative case: a healthy backup running keeps the all-clear, counting all
        // three, and the last successful run is the latest that ended (3 hours ago), not now.
        ServiceLocator.Config.Update(cfg => cfg.Backups.Remove(cfg.Backups.Single(b => b.Id == warned.Id)));
        var fixedC = Make("local_c", 4, BackupRunStatus.Success);
        ServiceLocator.Config.Update(cfg => cfg.Backups.Add(fixedC));
        await ctx.Driver.PumpAsync(300);
        await HealthRead();
        Card(good).SetRunning(now.AddMinutes(-1));
        await ctx.Driver.PumpAsync(200);
        await HealthRead();
        Assert.Equal("ok", vm.HealthClass);
        Assert.Equal("All 3 backups are healthy", vm.HealthHeadline);
        Assert.Equal("Last successful run: " + HumanFormat.Ago(now.AddHours(-3), DateTime.UtcNow), vm.HealthDetail);
        ctx.Snapshot(host, "healthy-backup-running",
            "local_d runs; the banner says All 3 backups are healthy and Last successful run: 3h ago, not now.");
    }
}
