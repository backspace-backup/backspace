using System;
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
/// U305 (owner, 4 December 2026): a Custom entry in the schedule list shows
/// Every [N] [Hours/Days/Weeks], here with a start day, and the next run.
/// Saved, the backup's card says when it runs next. Owner's choice A: a fixed
/// calendar from the start day.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S123_CustomSchedule : ScenarioBase
{
    protected override string ScenarioName => "S123-custom-schedule";

    [AvaloniaFact] public async Task Run_S123() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var dest = new Destination { Name = "Google Drive", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("repo") };
        var backup = new Backup { Name = "local_c", SourcePaths = { ctx.MakeSource("c", targetBytes: 20_000) } };
        backup.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(dest); cfg.Backups.Add(backup); });

        var vm = new BackupEditorViewModel(backup, isNew: false);
        var window = ctx.Driver.Show(new BackupEditorWindow { DataContext = vm, Width = 980, Height = 820 });
        Assert.True(ctx.Driver.WaitFor(() => window.GetVisualDescendants().OfType<TabControl>().Any()));
        window.GetVisualDescendants().OfType<TabControl>().First().SelectedIndex = 1;
        await ctx.Driver.PumpAsync(200);

        var custom = window.FindControl<StackPanel>("CustomSchedule")!;
        Assert.False(custom.IsEffectivelyVisible); // Daily: nothing more to set.
        Assert.Contains(ScheduleFrequency.Custom, vm.AvailableFrequencies);
        vm.Frequency = ScheduleFrequency.Custom;
        vm.CustomEvery = 3;
        vm.CustomUnit = ScheduleUnit.Days;
        vm.StartDate = DateTime.Today;
        vm.TimeOfDay = TimeSpan.FromHours(20);
        await ctx.Driver.PumpAsync(300);
        Assert.True(custom.IsEffectivelyVisible);
        var expectedNext = new BackupSchedule { Frequency = ScheduleFrequency.Custom, CustomEvery = 3, CustomUnit = ScheduleUnit.Days,
            StartDate = DateTime.Today, TimeOfDay = TimeSpan.FromHours(20) }.DescribeNextRun(DateTime.Now);
        Assert.Equal("Next: " + expectedNext, vm.CustomPreview);
        Assert.StartsWith("Every 3 days at ", vm.SummaryBackups);
        ctx.Snapshot(window, "every three days",
            "Schedule tab: Frequency Custom, then \"Every [3] [Days] starting [today]\" and under it \"Next: … (Every 3 days)\".");

        // Weeks: the start day's weekday is part of the description.
        vm.CustomUnit = ScheduleUnit.Weeks;
        vm.CustomEvery = 2;
        await ctx.Driver.PumpAsync(200);
        Assert.Contains($"Every 2 weeks ({DateTime.Today:ddd})", vm.CustomPreview);
        vm.CustomUnit = ScheduleUnit.Days;
        vm.CustomEvery = 3;
        await ctx.Driver.PumpAsync(100);

        // Saved as set: the scheduler reads these.
        Assert.NotNull(vm.CommitToWorking());
        var saved = vm.Working.Schedule;
        Assert.Equal(ScheduleFrequency.Custom, saved.Frequency);
        Assert.Equal(3, saved.CustomEvery);
        Assert.Equal(ScheduleUnit.Days, saved.CustomUnit);
        Assert.Equal(DateTime.Today, saved.StartDate);
        ServiceLocator.Config.SaveBackupEdit(vm.Working);
        window.Close();

        // The card says when it runs next.
        using var main = new MainWindowViewModel();
        var host = ctx.Driver.Show(new MainWindow { Width = 1100, Height = 700, DataContext = main });
        await ctx.Driver.PumpAsync(300);
        var card = main.Backups.Cards.Single(c => c.Id == backup.Id);
        Assert.Contains("(Every 3 days)", card.NextRunLabel);
        ctx.Snapshot(host, "card says when",
            "The local_c card reads \"Next: … (Every 3 days)\".");

        // U350 (owner, 8 December 2026): every two days, made at 16:00 and run
        // at once, still said "Next: tonight 20:00". The first backup stands
        // for the first scheduled one: the next is two days later.
        var soon = DateTime.Now.AddMinutes(90);
        // It needs a time later today: not within 90 minutes of midnight.
        if (soon.Date != DateTime.Today) return;
        var timeToday = new TimeSpan(soon.Hour, soon.Minute, 0);
        ServiceLocator.Config.Update(cfg =>
        {
            var b = cfg.Backups.Single(x => x.Id == backup.Id);
            b.Schedule.CustomEvery = 2;
            b.Schedule.TimeOfDay = timeToday;
            b.Schedule.StartDate = DateTime.Today;
        });
        await ctx.Driver.PumpAsync(300);
        var today = ServiceLocator.Config.Current.Backups.Single(x => x.Id == backup.Id).Schedule;
        Assert.Equal(DateTime.Today.Add(timeToday), today.ComputeNextFire(DateTime.Now));
        await main.Backups.RunNowCommand.ExecuteAsync(card);
        for (var i = 0; i < 200 && card.IsRunning; i++) await ctx.Driver.PumpAsync(50);
        await ctx.Driver.PumpAsync(300);
        var moved = ServiceLocator.Config.Current.Backups.Single(x => x.Id == backup.Id);
        Assert.NotNull(moved.LastSuccessUtc);
        Assert.Equal(DateTime.Today.AddDays(2), moved.Schedule.StartDate);
        Assert.Equal(DateTime.Today.AddDays(2).Add(timeToday), moved.Schedule.ComputeNextFire(DateTime.Now));
        Assert.Equal(moved.Schedule.DescribeNextRun(DateTime.Now), card.NextRunLabel);
        Assert.DoesNotContain(today.DescribeNextRun(DateTime.Now), card.NextRunLabel);
        ctx.Snapshot(host, "first backup stands for today's run",
            "Every 2 days at a time later today, run at once after it was made: once the backup ends the card's Next is two days from now at that time, not later today (U350).");

        // The owner, same day: "daily backup should behave the same way".
        ServiceLocator.Config.Update(cfg =>
        {
            var b = cfg.Backups.Single(x => x.Id == backup.Id);
            b.Schedule.Frequency = ScheduleFrequency.Daily;
            b.Schedule.StartDate = null;
            b.LastSuccessUtc = null;
        });
        await ctx.Driver.PumpAsync(300);
        var daily = ServiceLocator.Config.Current.Backups.Single(x => x.Id == backup.Id).Schedule;
        Assert.Equal(DateTime.Today.Add(timeToday), daily.ComputeNextFire(DateTime.Now));
        await main.Backups.RunNowCommand.ExecuteAsync(card);
        for (var i = 0; i < 200 && card.IsRunning; i++) await ctx.Driver.PumpAsync(50);
        await ctx.Driver.PumpAsync(300);
        var tomorrow = ServiceLocator.Config.Current.Backups.Single(x => x.Id == backup.Id);
        Assert.NotNull(tomorrow.LastSuccessUtc);
        Assert.Equal(DateTime.Today.AddDays(1), tomorrow.Schedule.StartDate);
        Assert.Equal(DateTime.Today.AddDays(1).Add(timeToday), tomorrow.Schedule.ComputeNextFire(DateTime.Now));
        Assert.Equal(tomorrow.Schedule.DescribeNextRun(DateTime.Now), card.NextRunLabel);
        Assert.StartsWith("Tomorrow", card.NextRunLabel);
        ctx.Snapshot(host, "daily first backup stands for today's run",
            "Daily at a time later today, run at once after it was made: once the backup ends the card's Next is tomorrow at that time, not later today (U350).");
    }
}
