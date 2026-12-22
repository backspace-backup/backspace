using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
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
/// What the Backups page says as the window opens. U433 (owner, 20 December
/// 2026): "says 'Last backup' NEVER RUN for all of them! It is like maybe it
/// timed out reading stuff": while the histories can't be read, no backup is
/// ever shown as never run. U436: two backups whose evening run the schedule
/// had passed over were orange as late, and a check started by hand turned the
/// banner to "All 3 backups are healthy" beside them.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S156_BackupsWhenTheWindowOpens : ScenarioBase
{
    protected override string ScenarioName => "S156-backups-when-the-window-opens";
    [AvaloniaFact] public async Task Run_S156() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var retry = BackupCardViewModel.HistoryRetry;
        BackupCardViewModel.HistoryRetry = TimeSpan.FromSeconds(2);
        try { await Page(ctx); }
        finally { BackupCardViewModel.HistoryRetry = retry; }
    }

    private static async Task Page(ScenarioContext ctx)
    {
        var now = DateTime.UtcNow;
        var drive = new Destination { Name = "Google Drive - backspace", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("drive") };
        // Daily, next due in four hours: the last scheduled time was 20 hours ago.
        var daily = DateTime.Now.AddHours(4);
        Backup Make(string name, double startedHoursAgo)
        {
            var b = new Backup { Name = name, SourcePaths = { ctx.MakeSource(name, targetBytes: 4096) }, CreatedUtc = now.AddDays(-60), SkipNotificationGraceDays = 7,
                Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Daily, TimeOfDay = new TimeSpan(daily.Hour, daily.Minute, 0) } };
            b.Targets.Add(new BackupTarget { DestinationId = drive.Id, StorageName = "default" });
            ServiceLocator.Logs.AppendRun(new RunRecord { BackupId = b.Id, BackupName = name, Kind = RunKind.Backup, Status = BackupRunStatus.Success,
                StartedUtc = now.AddHours(-startedHoursAgo), EndedUtc = now.AddHours(-startedHoursAgo + 0.6), Summary = "Backup completed" });
            return b;
        }
        // The owner's three: two completed 9 hours before the scheduled time,
        // which was passed over, and one that ran on time.
        var backups = new[] { Make("local_c", 29), Make("local_d", 29), Make("local_dropbox", 20) };
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(drive); cfg.Backups.AddRange(backups); });
        var files = backups.SelectMany(b => new[] { "history.json", "timeline.json" }.Select(f => Path.Combine(Path.GetDirectoryName(ServiceLocator.Logs.GetHistoryFile(b.Id))!, f)))
            .Where(File.Exists).ToDictionary(f => f, File.ReadAllText);
        Assert.NotEmpty(files);
        foreach (var file in files.Keys) File.WriteAllText(file, "{ damaged");

        using var main = new MainWindowViewModel();
        var host = ctx.Driver.Show(new MainWindow { Width = 1300, Height = 900, DataContext = main });
        var vm = (BackupsViewModel)host.GetVisualDescendants().OfType<BackupsView>().Single().DataContext!;
        bool Says(string text) => host.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text?.Contains(text, StringComparison.OrdinalIgnoreCase) == true);
        async Task Until(Func<bool> done, string what)
        {
            for (var i = 0; i < 300 && !done(); i++) { Assert.False(Says("never run"), "A backup was shown as never run."); await ctx.Driver.PumpAsync(50); }
            Assert.True(done(), what);
        }

        // ---- U433: the histories can't be read yet ----
        await ctx.Driver.PumpAsync(300);
        Assert.All(vm.Cards, c => Assert.Equal("Reading its history…", c.LastRunLabel));
        Assert.Empty(vm.AffectedBackups);
        ctx.Snapshot(host, "histories-not-read-yet", "The window opened before the histories could be read: each card says Reading its history…, none says Never run, and nothing is flagged.");
        await Until(() => vm.Cards.All(c => c.LastRunLabel.StartsWith("Its history could not be read", StringComparison.Ordinal)), "The cards never said their history can't be read.");
        ctx.Snapshot(host, "histories-unreadable", "The histories still can't be read: the cards say so and keep trying, still never Never run.");
        foreach (var (file, text) in files) File.WriteAllText(file, text);
        await Until(() => vm.Cards.All(c => !c.HistoryUnread && c.StatusClass == "ok"), "The cards did not recover once their history could be read.");

        // ---- U436: the evening's runs were passed over, and nothing is late ----
        BackupCardViewModel Card(string name) => vm.Cards.Single(c => c.Name == name);
        Assert.All(vm.Cards, c => Assert.False(c.MissedSchedule));
        Assert.Empty(vm.AffectedBackups);
        Assert.Equal("ok", vm.HealthClass);
        ctx.Snapshot(host, "nothing-is-late", "The same three backups once read: local_c and local_d completed 9 hours before last evening's scheduled time, which was passed over for that. All three are green and so is the banner.");

        // ---- a backup that is late past its grace period, and a check started beside it ----
        ServiceLocator.Config.Update(cfg => { foreach (var b in cfg.Backups) b.SkipNotificationGraceDays = 0; });
        foreach (var card in vm.Cards) card.UtcNow = () => now.AddHours(card.Name == "local_c" ? 6 : 0);
        foreach (var card in vm.Cards) { card.Apply(ServiceLocator.Config.Current.Backups.Single(b => b.Id == card.Id)); card.RefreshTimes(); }
        await ctx.Driver.PumpAsync(100);
        Assert.True(Card("local_c").MissedSchedule);
        Assert.Equal("local_c", Assert.Single(vm.AffectedBackups).Name);
        Card("local_dropbox").SetRunning(now, "check");
        await ctx.Driver.PumpAsync(100);
        Assert.Equal("local_c", Assert.Single(vm.AffectedBackups).Name);
        Assert.Equal("warn", vm.HealthClass);
        ctx.Snapshot(host, "a-check-beside-a-late-backup", "local_c is late and orange; a check of local_dropbox runs. The banner still names local_c instead of saying every backup is healthy.");
    }
}
